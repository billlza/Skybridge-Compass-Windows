using System.Globalization;
using System.Text;

namespace Skybridge.WinClient.Services;

// Advertised names are for presentation only. No endpoint, address, TXT
// payload, signed identity or pairing action leaves this catalog.
internal enum ReceiverKind { AppleTv, HomePod, Other }
internal sealed record ReceiverLabel(string Name, ReceiverKind Kind)
{
    internal bool Visible(bool showHomePod, bool showOther) => Kind switch
    {
        ReceiverKind.AppleTv => true,
        ReceiverKind.HomePod => showHomePod,
        ReceiverKind.Other => showOther,
        _ => false
    };
}

internal static class AirPlayCatalog
{
    private static readonly IReadOnlyList<string> Services = Array.AsReadOnly(
        new[] { "_airplay._tcp", "_raop._tcp", "_companion-link._tcp", "_homekit._tcp" });
    internal const int Limit = 128;
    internal static bool Supports(string service) => Services.Contains(service, StringComparer.OrdinalIgnoreCase);

    internal static bool Matches(string service, string fullName)
    {
        var suffix = "." + service + ".local";
        var name = fullName.EndsWith('.') ? fullName[..^1] : fullName;
        return Supports(service) && name.Length > suffix.Length && name.Length <= 255 &&
            name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<IReadOnlyList<ReceiverLabel>> BrowseAsync(
        IWindowsDnsSdBrowseClient browser, int seconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (seconds is < 1 or > 300) throw new ArgumentOutOfRangeException(nameof(seconds));
        var snapshot = await browser.BrowseAsync(
            new(Services, DiscoveryBrowserAction.Start, false, Math.Min(seconds, 30)), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Project(snapshot);
    }

    internal static IReadOnlyList<ReceiverLabel> Project(WindowsDnsSdBrowseSnapshot snapshot)
    {
        if (snapshot.Facts.Any(f => f.Value is "invalid" or "unavailable" or "marshal error" or "cancelled"))
            throw new InvalidOperationException("Windows did not complete receiver discovery.");
        if (snapshot.Records.Count > Limit)
            throw new InvalidDataException("The receiver catalog exceeded its size limit.");
        var receivers = new Dictionary<string, ReceiverLabel>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in snapshot.Records)
        {
            if (!Matches(record.Service, record.InstanceName))
                throw new InvalidDataException("The response did not belong to this local service.");
            var service = record.Service.ToLowerInvariant();
            var name = record.InstanceName.TrimEnd('.')[..^("." + service + ".local").Length];
            if (service == "_raop._tcp" && name.Length > 13 && name[12] == '@' && name.Take(12).All(char.IsAsciiHexDigit))
                name = name[13..];
            var cleaned = new StringBuilder();
            foreach (var rune in name.EnumerateRunes())
            {
                if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue;
                if (cleaned.Length + rune.Utf16SequenceLength > 100) break;
                cleaned.Append(rune);
            }
            name = cleaned.ToString().Trim();
            if (name.Length == 0) continue;
            string? model = null;
            foreach (var pair in record.TxtRecord.Split(';'))
            {
                int i = pair.IndexOf('=');
                if (i > 0 && (pair[..i].Equals("model", StringComparison.OrdinalIgnoreCase) ||
                    pair[..i].Equals("am", StringComparison.OrdinalIgnoreCase)))
                {
                    model = pair[(i + 1)..].Trim();
                    if (model.Length != 0) break;
                }
            }
            var type = Classify(name, model);
            // These two auxiliary registrations alone do not indicate an audio receiver.
            if (type == ReceiverKind.Other && service is "_companion-link._tcp" or "_homekit._tcp") continue;
            if (!receivers.TryGetValue(name, out var existing) || existing.Kind == ReceiverKind.Other)
                receivers[name] = new(name, type);
        }
        return receivers.Values.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static ReceiverKind Classify(string name, string? model)
    {
        if (model?.StartsWith("AppleTV", StringComparison.OrdinalIgnoreCase) == true) return ReceiverKind.AppleTv;
        if (model?.StartsWith("AudioAccessory", StringComparison.OrdinalIgnoreCase) == true ||
            model?.StartsWith("HomePod", StringComparison.OrdinalIgnoreCase) == true) return ReceiverKind.HomePod;
        if (name.Contains("Apple TV", StringComparison.OrdinalIgnoreCase)) return ReceiverKind.AppleTv;
        return name.Contains("HomePod", StringComparison.OrdinalIgnoreCase) ? ReceiverKind.HomePod : ReceiverKind.Other;
    }
}
