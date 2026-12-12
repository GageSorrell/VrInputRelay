using System.Collections.ObjectModel;
using System.Text;
using System.Text.RegularExpressions;

namespace VrInputRelay.Core.ViewModels;

/// <summary>One diagnostics line.</summary>
public sealed record DiagnosticEntry(DateTimeOffset Time, string Category, string Text)
{
    /// <summary>The line as shown and copied.</summary>
    public string Display => $"{Time.ToLocalTime():HH:mm:ss}  {Category,-8} {Text}";

    /// <inheritdoc />
    public override string ToString() => Display;
}

/// <summary>
/// Private diagnostics: a short, in-memory history of service activity that is
/// never written to disk or sent anywhere. The service protocol has no field
/// for key presses, so no keystroke can appear here. Bluetooth addresses are
/// shortened to their last two bytes, and long lines are cut.
/// </summary>
/// <remarks>Not thread-safe: add entries on the UI thread.</remarks>
public sealed partial class DiagnosticsLog(int capacity = 400)
{
    private const int MaxLength = 300;

    /// <summary>The entries, oldest first.</summary>
    public ObservableCollection<DiagnosticEntry> Entries { get; } = [];

    /// <summary>Adds a sanitized entry, dropping the oldest when full.</summary>
    public void Add(string category, string text, DateTimeOffset? time = null)
    {
        Entries.Add(new DiagnosticEntry(time ?? DateTimeOffset.Now, category, Sanitize(text)));
        while (Entries.Count > capacity)
            Entries.RemoveAt(0);
    }

    /// <summary>All entries as text, for copying.</summary>
    public string Export()
    {
        var text = new StringBuilder();
        foreach (var entry in Entries)
            text.AppendLine(entry.Display);
        return text.ToString();
    }

    /// <summary>Shortens Bluetooth addresses, removes control characters, and cuts long text.</summary>
    public static string Sanitize(string text)
    {
        string masked = Address().Replace(text, match => "••:••:••:••:" + match.Value[^5..]);
        var clean = new StringBuilder(Math.Min(masked.Length, MaxLength + 1));
        foreach (char character in masked)
        {
            if (clean.Length >= MaxLength)
            {
                clean.Append('…');
                break;
            }
            clean.Append(char.IsControl(character) ? ' ' : character);
        }
        return clean.ToString();
    }

    /* Six hex pairs with one separator throughout. Windows ids glue an address to text, as in "BluetoothLE00:1a:…". */
    [GeneratedRegex("[0-9A-Fa-f]{2}([:-])(?:[0-9A-Fa-f]{2}\\1){4}[0-9A-Fa-f]{2}(?![0-9A-Fa-f])")]
    private static partial Regex Address();
}
