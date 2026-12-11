using System.Text;
using System.Text.RegularExpressions;
using Dalamud.Bindings.ImGui;

namespace Workshoppa.Windows;

internal static class QueueClipboard
{
    private static readonly Regex CountAndName = new(@"^(\d{1,5})[xX×]?\s+(.+)$", RegexOptions.Compiled);

    internal static bool TryParseLine(string line, out int quantity, out string name)
    {
        var match = CountAndName.Match(line);
        name = match.Groups[2].Value;
        quantity = 0;
        return match.Success && int.TryParse(match.Groups[1].Value, out quantity);
    }

    // The managed ImGui wrapper can throw when the clipboard does not contain text.
    internal static unsafe string? GetText()
    {
        byte* ptr = ImGuiNative.GetClipboardText();
        if (ptr == null)
            return null;

        int byteCount = 0;
        while (ptr[byteCount] != 0)
            ++byteCount;
        return Encoding.UTF8.GetString(ptr, byteCount);
    }
}
