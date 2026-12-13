using System;
using System.Linq;
using System.Net.Mail;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Skybridge.WinClient.Services;

internal enum ProfileStatus
{
    Saved, ConfirmEmail, AvatarProjected, Invalid, Unchanged, SessionChanged, Rejected,
    Unconfirmed, LocalWriteFailed, AvatarNotPublished
}

// The editor holds no tokens. A new login, even as the same user, invalidates the draft.
internal sealed class ProfileSnapshot(object owner, string name, string email, string phone)
{
    internal object Owner { get; } = owner;
    internal string Name { get; } = name;
    internal string Email { get; } = email;
    internal string Phone { get; } = phone;
}

internal sealed class ProfileChange
{
    internal const int MaxPhotoBytes = 2 * 1024 * 1024;
    internal string? Name { get; private init; }
    internal string? Email { get; private init; }
    internal string? Phone { get; private init; }
    internal byte[]? Photo { get; private init; }

    private ProfileChange() { }

    internal static ProfileStatus? Prepare(ProfileSnapshot start, string name, string email, string phone,
        byte[]? jpeg, out ProfileChange? result)
    {
        result = null;
        name = name.Trim();
        email = email.Trim();
        phone = phone.Trim();
        bool rename = name != start.Name;
        bool mail = !string.Equals(email, start.Email, StringComparison.OrdinalIgnoreCase);
        bool contact = phone != start.Phone;
        if (jpeg is not null)
        {
            // The photo has its own save and confirmation. Never claim both changes
            // succeeded on a partial storage or metadata write.
            if (rename || mail || contact || jpeg.Length is < 4 or > MaxPhotoBytes ||
                jpeg[0] != 0xff || jpeg[1] != 0xd8 || jpeg[^2] != 0xff || jpeg[^1] != 0xd9)
                return ProfileStatus.Invalid;
            result = new ProfileChange { Photo = (byte[])jpeg.Clone() };
            return null;
        }
        if (!rename && !mail && !contact) return ProfileStatus.Unchanged;
        if (rename && (name.Length == 0 || name.EnumerateRunes().Count() > 64 ||
            name.Any(char.IsControl) || name.IndexOfAny(['\u2028', '\u2029', '\ufffd']) >= 0 ||
            Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name)) != name))
            return ProfileStatus.Invalid;
        if (mail && (email.Length > 254 || email.Any(char.IsWhiteSpace) || email.Any(char.IsControl) ||
            !MailAddress.TryCreate(email, out var parsed) || parsed.Address != email || !parsed.Host.Contains('.')))
            return ProfileStatus.Invalid;
        if (contact && (phone.Length is < 8 or > 16 || phone[0] != '+' || phone[1] == '0' ||
            !phone.Skip(1).All(char.IsAsciiDigit)))
            return ProfileStatus.Invalid;
        result = new ProfileChange { Name = rename ? name : null, Email = mail ? email : null, Phone = contact ? phone : null };
        return null;
    }
}

internal readonly record struct ProfileReply(ProfileStatus Status, string? AvatarUrl = null);

internal interface IAccountProfileClient
{
    Task<ProfileReply> SaveProfileAsync(string subject, string accessToken, ProfileChange change, CancellationToken token);
}
