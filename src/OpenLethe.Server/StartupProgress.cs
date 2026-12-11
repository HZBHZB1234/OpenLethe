using System.Text;

namespace OpenLethe.Server;

/// Publishes what the server is busy with <b>before</b> it can answer /health.
///
/// Why this exists: the launcher's dashboard window shows one sentence per state and reads
/// exactly one file - <c>PortableLethe\state\dashboard-host.txt</c>, written by the host. The
/// server cannot write that file (two writers, and the host owns its state machine). But the
/// server is the part that takes the time: Kestrel does not bind until after the static-data
/// bootstrap (Program.cs calls it before app.RunAsync), so on the first launch after a game
/// patch the server spends 30-90 s rewriting every table in the game while /health is
/// unreachable. The window then had nothing to show but "starting the local server" for that
/// whole time, which is indistinguishable from a hang - and closing it killed the unpack
/// halfway, so the next attempt started over from zero.
///
/// This file is the server's own progress channel: <c>state\server-startup.txt</c>, line-based
/// key=value, the same shape as dashboard-host.txt. The host relays it into its status.<br/>
/// <c>stage</c> is a CODE, localized by the window (limbus_i18n.c) - the same rule the host
/// follows, so an override language pack can translate it without a rebuild. <c>detail</c> is
/// free text and is drawn dimmed.
///
/// Nothing here may fail a launch: the only reader is a progress window.
public static class StartupProgress
{
    private static string? _path;

    /// <summary>
    /// Called once at startup with <see cref="LocalPaths.StartupProgressPath"/>. Null means no
    /// framework started this process (a bare <c>dotnet run</c>): nobody is watching, so every
    /// call becomes a no-op.
    /// </summary>
    public static void Initialize(string? path) => _path = path;

    /// <summary>Reports a phase. An empty <paramref name="stage"/> clears the file.</summary>
    public static void Stage(string stage, string detail = "")
    {
        if (string.IsNullOrEmpty(_path)) return;

        try
        {
            if (string.IsNullOrEmpty(stage))
            {
                File.Delete(_path);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var text = new StringBuilder()
                .Append("stage=").Append(OneLine(stage)).Append('\n')
                .Append("detail=").Append(OneLine(detail)).Append('\n')
                .ToString();
            File.WriteAllText(_path, text, new UTF8Encoding(false));
        }
        catch
        {
            // a failed progress report costs the window one sentence, never the launch
        }
    }

    public static void Clear() => Stage("");

    /// <summary>Values are line-based, so a newline inside one would break the reader.</summary>
    private static string OneLine(string text) =>
        string.IsNullOrEmpty(text) ? "" : text.Replace('\r', ' ').Replace('\n', ' ');
}
