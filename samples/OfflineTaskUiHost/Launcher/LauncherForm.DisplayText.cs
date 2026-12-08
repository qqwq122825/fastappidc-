namespace Node.Host;

internal sealed partial class LauncherForm
{
    // Presentation only. Never apply to account/password, identifiers or raw API evidence.
    private static string DisplayText(string? text)=>(text??"").Replace("（模拟）","").Replace("(模拟)","").Replace("模拟","");
}
