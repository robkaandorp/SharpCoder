using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SharpCoder;

namespace SharpCoder.Tests;

public class RuntimeContextProjectionTests
{
    [Fact]
    public void ProjectMessages_ZeroAllocFastPath_WhenNoFooterPresent()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "hi"),
            new(ChatRole.Assistant, "ok"),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "res")])
        };

        var projected = RuntimeContextProjection.ProjectMessages(messages);
        Assert.Same(messages, projected);
    }

    [Fact]
    public void ProjectMessages_UserWithTextAndImage_PreservesMetadata_DropsRawRepresentation_NeverMutatesInput()
    {
        var rawMsg = new object();
        var rawText = new object();
        var created = new DateTimeOffset(2026, 4, 17, 10, 0, 0, TimeSpan.Zero);
        var textContent = new TextContent("describe")
        {
            RawRepresentation = rawText,
            AdditionalProperties = new AdditionalPropertiesDictionary { ["keep"] = "v1" }
        };
        var imageContent = new DataContent(new byte[] { 1, 2, 3 }, "image/png");
        var user = new ChatMessage(ChatRole.User, [textContent, imageContent])
        {
            AuthorName = "alice",
            MessageId = "msg-1",
            CreatedAt = created,
            RawRepresentation = rawMsg,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [RuntimeContextMetadata.FooterKey] = "[runtime: tag]",
                ["custom"] = 42
            }
        };

        var projectedList = RuntimeContextProjection.ProjectMessages([user]).ToList();
        var projected = Assert.Single(projectedList);

        Assert.NotSame(user, projected);
        Assert.Equal("alice", projected.AuthorName);
        Assert.Equal("msg-1", projected.MessageId);
        Assert.Equal(created, projected.CreatedAt);
        Assert.Null(projected.RawRepresentation);
        Assert.NotNull(projected.AdditionalProperties);
        Assert.False(projected.AdditionalProperties!.ContainsKey(RuntimeContextMetadata.FooterKey));
        Assert.Equal(42, projected.AdditionalProperties["custom"]);

        var projectedText = Assert.IsType<TextContent>(projected.Contents[0]);
        Assert.Equal("describe\n\n[runtime: tag]", projectedText.Text);
        Assert.Null(projectedText.RawRepresentation);
        Assert.Equal("v1", projectedText.AdditionalProperties?["keep"]);
        Assert.Same(imageContent, projected.Contents[1]);

        // Canonical input remains untouched
        Assert.Equal("describe", textContent.Text);
        Assert.Same(rawMsg, user.RawRepresentation);
        Assert.True(user.AdditionalProperties.ContainsKey(RuntimeContextMetadata.FooterKey));
    }

    [Fact]
    public void ProjectMessages_ImageOnlyUser_AppendsTextFooter()
    {
        var imageContent = new DataContent(new byte[] { 1, 2, 3 }, "image/png");
        var user = new ChatMessage(ChatRole.User, [imageContent]);
        RuntimeContextMetadata.StampMessage(user, "[runtime: img-tag]");

        var projected = RuntimeContextProjection.ProjectMessages([user]).Single();
        Assert.Equal(2, projected.Contents.Count);
        Assert.Same(imageContent, projected.Contents[0]);
        var footerContent = Assert.IsType<TextContent>(projected.Contents[1]);
        Assert.Equal("[runtime: img-tag]", footerContent.Text);
    }

    [Fact]
    public void ProjectMessages_ToolResults_OptionARules_AndPersistenceParity()
    {
        var poco = new CustomPoco { Value = 7 };
        var objJson = JsonDocument.Parse("{\"k\":1}").RootElement.Clone();
        var strJson = JsonDocument.Parse("\"json string\"").RootElement.Clone();
        var nullJson = JsonDocument.Parse("null").RootElement.Clone();

        var frcString = new FunctionResultContent("c1", "plain");
        var frcJsonStr = new FunctionResultContent("c2", strJson);
        var frcNull = new FunctionResultContent("c3", null);
        var frcJsonNull = new FunctionResultContent("c4", nullJson);
        var frcObj = new FunctionResultContent("c5", objJson);
        var frcPoco = new FunctionResultContent("c6", poco);

        foreach (var frc in new[] { frcString, frcJsonStr, frcNull, frcJsonNull, frcObj, frcPoco })
        {
            frc.AdditionalProperties = new AdditionalPropertiesDictionary { ["keep"] = true };
            RuntimeContextMetadata.StampFunctionResult(frc, "[took 5ms]", 5);
        }

        var toolMsg = new ChatMessage(ChatRole.Tool, [frcString, frcJsonStr, frcNull, frcJsonNull, frcObj, frcPoco]);
        var projected = RuntimeContextProjection.ProjectMessages([toolMsg]).Single();

        Assert.Equal("plain\n[took 5ms]", Assert.IsType<FunctionResultContent>(projected.Contents[0]).Result);
        Assert.Equal("json string\n[took 5ms]", Assert.IsType<FunctionResultContent>(projected.Contents[1]).Result);
        Assert.Equal("[took 5ms]", Assert.IsType<FunctionResultContent>(projected.Contents[2]).Result);
        Assert.Equal("[took 5ms]", Assert.IsType<FunctionResultContent>(projected.Contents[3]).Result);
        // Non-string structured JSON and POCOs keep their Result unprojected AND have internal
        // sharpcoder.* metadata scrubbed from the outbound wire copy.
        var projectedObj = Assert.IsType<FunctionResultContent>(projected.Contents[4]);
        Assert.Equal(objJson.GetRawText(), ((JsonElement)projectedObj.Result!).GetRawText());
        Assert.Equal(true, projectedObj.AdditionalProperties?["keep"]);
        Assert.False(projectedObj.AdditionalProperties!.ContainsKey(RuntimeContextMetadata.FooterKey));
        Assert.False(projectedObj.AdditionalProperties.ContainsKey(RuntimeContextMetadata.ElapsedMsKey));

        var projectedPoco = Assert.IsType<FunctionResultContent>(projected.Contents[5]);
        Assert.Same(poco, projectedPoco.Result);
        Assert.Equal(true, projectedPoco.AdditionalProperties?["keep"]);
        Assert.False(projectedPoco.AdditionalProperties!.ContainsKey(RuntimeContextMetadata.FooterKey));
        Assert.False(projectedPoco.AdditionalProperties.ContainsKey(RuntimeContextMetadata.ElapsedMsKey));

        // Unrelated AdditionalProperties preserved and reserved keys stripped on projected copies
        var firstProjected = Assert.IsType<FunctionResultContent>(projected.Contents[0]);
        Assert.Equal(true, firstProjected.AdditionalProperties?["keep"]);
        Assert.False(firstProjected.AdditionalProperties!.ContainsKey(RuntimeContextMetadata.FooterKey));
        Assert.False(firstProjected.AdditionalProperties.ContainsKey(RuntimeContextMetadata.ElapsedMsKey));
    }

    [Fact]
    public async Task ProjectMessages_IdenticalAcrossLiveSaveLoadForkAndCompactionSnapshot()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"sc-rc-proj-{Guid.NewGuid():N}.json");
        try
        {
            var session = AgentSession.Create("parity");
            var u1 = new ChatMessage(ChatRole.User, "run");
            RuntimeContextMetadata.StampMessage(u1, "[runtime: turn-footer]");

            var tString = new FunctionResultContent("c1", "ok");
            var tJsonString = new FunctionResultContent("c2", "{\"status\":\"Completed\"}");
            var tNull = new FunctionResultContent("c3", null);
            var tObj = new FunctionResultContent("c4", JsonDocument.Parse("{\"x\":1}").RootElement.Clone());
            RuntimeContextMetadata.StampFunctionResult(tString, "[took 10ms]", 10);
            RuntimeContextMetadata.StampFunctionResult(tJsonString, "[took 20ms]", 20);
            RuntimeContextMetadata.StampFunctionResult(tNull, "[took 30ms]", 30);
            RuntimeContextMetadata.StampFunctionResult(tObj, "[took 40ms]", 40);

            session.MessageHistory.Add(u1);
            session.MessageHistory.Add(new ChatMessage(ChatRole.Assistant, [
                new FunctionCallContent("c1", "t1"),
                new FunctionCallContent("c2", "t2"),
                new FunctionCallContent("c3", "t3"),
                new FunctionCallContent("c4", "t4")
            ]));
            session.MessageHistory.Add(new ChatMessage(ChatRole.Tool, [tString, tJsonString, tNull, tObj]));

            await session.SaveAsync(tempFile, TestContext.Current.CancellationToken);
            var loaded = await AgentSession.LoadAsync(tempFile, TestContext.Current.CancellationToken);
            var forked = loaded.Fork();
            var snapshot = CompactionSnapshot.Create(loaded, loaded.MessageHistory.ToList());

            var liveProj = DescribeProjected(RuntimeContextProjection.ProjectMessages(session.MessageHistory));
            var loadedProj = DescribeProjected(RuntimeContextProjection.ProjectMessages(loaded.MessageHistory));
            var forkedProj = DescribeProjected(RuntimeContextProjection.ProjectMessages(forked.MessageHistory));
            var snapProj = DescribeProjected(RuntimeContextProjection.ProjectMessages(snapshot.MessageHistory));

            Assert.Equal(liveProj, loadedProj);
            Assert.Equal(liveProj, forkedProj);
            Assert.Equal(liveProj, snapProj);

            // Verify structured object stays unprojected after JSON reload (JsonValueKind.Object)
            var loadedToolProjected = RuntimeContextProjection.ProjectMessages(loaded.MessageHistory)
                .Last()
                .Contents.OfType<FunctionResultContent>()
                .ToList();
            Assert.Equal("ok\n[took 10ms]", loadedToolProjected[0].Result);
            Assert.Equal("{\"status\":\"Completed\"}\n[took 20ms]", loadedToolProjected[1].Result);
            Assert.Equal("[took 30ms]", loadedToolProjected[2].Result);
            var fourthElem = Assert.IsType<JsonElement>(loadedToolProjected[3].Result);
            Assert.Equal(JsonValueKind.Object, fourthElem.ValueKind);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void ToolCallNameSanitizingChatClient_PreservesCreatedAtAndAdditionalProperties()
    {
        var created = new DateTimeOffset(2026, 4, 17, 9, 0, 0, TimeSpan.Zero);
        var call = new FunctionCallContent("call_1", "functions.bad_name", new Dictionary<string, object?> { ["a"] = 1 })
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoning_opaque"] = "sig-xyz" },
            RawRepresentation = new object()
        };
        var msg = new ChatMessage(ChatRole.Assistant, [call])
        {
            AuthorName = "gemini",
            MessageId = "m1",
            CreatedAt = created,
            AdditionalProperties = new AdditionalPropertiesDictionary { ["msg_prop"] = "keep" },
            RawRepresentation = new object()
        };

        var sanitized = CodingAgent.SanitizeOutboundToolCallNames([msg]).Single();
        Assert.Equal(created, sanitized.CreatedAt);
        Assert.Equal("keep", sanitized.AdditionalProperties?["msg_prop"]);
        Assert.Null(sanitized.RawRepresentation);

        var rewrittenCall = Assert.IsType<FunctionCallContent>(Assert.Single(sanitized.Contents));
        Assert.Equal("functions_bad_name", rewrittenCall.Name);
        Assert.Equal("sig-xyz", rewrittenCall.AdditionalProperties?["reasoning_opaque"]);
        Assert.Null(rewrittenCall.RawRepresentation);
    }

    private static List<string> DescribeProjected(IEnumerable<ChatMessage> messages)
    {
        var list = new List<string>();
        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.User)
            {
                list.Add("U:" + msg.Text);
            }
            else if (msg.Role == ChatRole.Tool)
            {
                foreach (var frc in msg.Contents.OfType<FunctionResultContent>())
                {
                    var s = frc.Result is JsonElement je
                        ? $"{je.ValueKind}:{JsonSerializer.Serialize(je)}"
                        : frc.Result?.ToString() ?? "<null>";
                    list.Add($"T:{frc.CallId}:{s}");
                }
            }
        }
        return list;
    }

    private sealed class CustomPoco
    {
        public int Value { get; set; }
    }
}
