using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>Friendly, compact labels shared by finished and in-flight tool renderings.</summary>
internal static class ToolDisplayLabels
{
    /// <summary>Returns the plain friendly label (not yet escaped for Spectre markup).</summary>
    public static string Plain(string name) => name switch
    {
        "read_file" => "Read",
        "edit_file" => "Edit",
        "write_file" => "Write",
        "load_skill" => "Skill",
        "list_skills" => "Skills",
        "glob" => "Glob",
        "grep" => "Grep",
        "execute_bash_command" => "Bash",
        "web_search" => "Search",
        "web_fetch" => "Fetch",
        "list_session_artifacts" => "Artifact List",
        "read_session_artifact" => "Artifact Read",
        "write_session_artifact" => "Artifact Write",
        "edit_session_artifact" => "Artifact Edit",
        "delete_session_artifact" => "Artifact Delete",
        "search_session_history" => "History Search",
        "git_commit" => "Git Commit",
        "git_push" => "Git Push",
        "git_fetch" => "Git Fetch",
        "git_pull" => "Git Pull",
        "ask_user" => "Question",
        "inspect_attachment" => "Inspect",
        "start_sub_agent" => "Sub-Agent Start",
        "await_sub_agents" => "Sub-Agents Await",
        "get_sub_agent_status" => "Sub-Agent Status",
        "list_sub_agent_models" => "Sub-Agent Models",
        "cancel_sub_agent" => "Sub-Agent Cancel",
        "ssh_exec" => "SSH Exec",
        "ssh_read_file" => "SSH Read",
        "ssh_list_dir" => "SSH List",
        "ssh_write_file" => "SSH Write",
        "ssh_edit_file" => "SSH Edit",
        "ssh_upload" => "SSH Upload",
        "ssh_download" => "SSH Download",
        _ => TerminalSanitizer.SanitizeSingleLine(name, 80),
    };

    /// <summary>Returns the friendly label escaped for direct use inside Spectre markup.</summary>
    public static string Markup(string name) => Spectre.Console.Markup.Escape(Plain(name));
}
