using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

namespace Theseus.Services.Ipc;

/// <summary>
/// Hands a one-line report to Charon (<c>Charon.Styx.Report(source, text) -> bool</c>), which passes it to
/// Styx, the companion app, for its Discord channel. The character's name is added on the way, so the
/// text never carries it. Fail-open: with Charon not loaded the report is simply not sent.
/// </summary>
public sealed class CharonReport
{
    public const string ReportGate = "Charon.Styx.Report";

    private readonly ICallGateSubscriber<string, string, bool> _report;

    public CharonReport(IDalamudPluginInterface pluginInterface)
        => _report = pluginInterface.GetIpcSubscriber<string, string, bool>(ReportGate);

    /// <summary>What became of the last report, for the debug view and the log.</summary>
    public string LastResult { get; private set; } = "nothing reported yet";

    public bool Send(string source, string text)
    {
        try
        {
            var sent = _report.InvokeFunc(source, text);
            LastResult = sent ? $"handed to Charon: {text}" : $"Charon refused (repeat or too many): {text}";
            return sent;
        }
        catch (IpcNotReadyError)
        {
            LastResult = "Charon is not loaded; not reported";
            return false;
        }
        catch (IpcError ex)
        {
            LastResult = $"Charon's report gate failed: {ex.Message}";
            return false;
        }
    }
}
