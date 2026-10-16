namespace AgyCliDashboard;

public sealed partial class MainWindow : Microsoft.UI.Xaml.Window
{
    private string? _stagedGeminiContext;
    private void InitGeminiSidebar() { }
    public void DisposeGeminiSidebar() { }
    public void UpdateGeminiTab(bool isGlobal, string projectPath, string projectName) { }
    public void ClearStagedGeminiContext() { }
    public System.Threading.Tasks.Task TriggerGeminiWebCodeAuditAsync(bool switchToGeminiTab = true, string? targetProjPath = null) => System.Threading.Tasks.Task.CompletedTask;
    public System.Threading.Tasks.Task CheckAndTriggerGeminiWebAuditOnTurnCompletionAsync(TerminalTabSession session) => System.Threading.Tasks.Task.CompletedTask;
}
