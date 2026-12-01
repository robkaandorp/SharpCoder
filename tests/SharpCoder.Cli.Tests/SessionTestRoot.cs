namespace SharpCoder.Cli.Tests;

/// <summary>Isolated home and workdirs for managed-session regression tests.</summary>
internal sealed class SessionTestRoot : IDisposable
{
    public string Root { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(),
        "sharpcoder-session-" + Guid.NewGuid().ToString("N"));

    public string HomePath => System.IO.Path.Combine(Root, "home");

    public string WorkDirectory => System.IO.Path.Combine(Root, "work");

    public string OtherWorkDirectory => System.IO.Path.Combine(Root, "other-work");

    public SessionTestRoot()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(WorkDirectory);
        Directory.CreateDirectory(OtherWorkDirectory);
    }

    public SharpCoderHome Home(SharpCoderHomeSource source = SharpCoderHomeSource.Default) =>
        new(HomePath, source);

    public CliOptions Options(
        string? workDirectory = null,
        bool noSessionHistory = false,
        bool newSessionRequested = false,
        string? newSessionName = null,
        string? openSessionName = null,
        bool forkSessionRequested = false,
        string? forkSessionName = null,
        bool readOnly = false,
        bool noEnvContext = false,
        bool noWebTools = false,
        ToolConfirmationMode? confirmTools = null,
        int? sessionRetentionDays = null,
        int? sessionMaxCheckpoints = null) => new()
    {
        WorkDirectory = workDirectory ?? WorkDirectory,
        HomePath = HomePath,
        HomeSource = SharpCoderHomeSource.CommandLine,
        NoSessionHistory = noSessionHistory,
        NewSessionRequested = newSessionRequested,
        NewSessionName = newSessionName,
        OpenSessionName = openSessionName,
        ForkSessionRequested = forkSessionRequested,
        ForkSessionName = forkSessionName,
        ReadOnly = readOnly,
        NoEnvContext = noEnvContext,
        NoWebTools = noWebTools,
        ConfirmTools = confirmTools ?? ToolConfirmationMode.Auto,
        SessionRetentionDays = sessionRetentionDays,
        SessionMaxCheckpoints = sessionMaxCheckpoints,
        Model = "copilot/test",
    };

    public void Dispose()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(20);
            }
        }
    }
}
