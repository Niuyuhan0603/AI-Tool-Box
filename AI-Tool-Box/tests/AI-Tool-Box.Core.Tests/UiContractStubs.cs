namespace AI_Tool_Box.Services
{
    // UI-independent enum lives in HtmlProjectService in the WinUI assembly.
    public enum HtmlProjectKind { Spreadsheet, Presentation, Document }
}
namespace AI_Tool_Box.Models
{
    public sealed class ChatTurn { public string Role { get; init; } = "user"; public string Content { get; init; } = ""; }
}
