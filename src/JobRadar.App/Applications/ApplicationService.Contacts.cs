using System.Net.Mail;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.App.Applications;

public sealed partial class ApplicationService
{
    /// <summary>
    /// Adds a contact to the application unless one with the same name (ignoring case and spaces) is already there; then that
    /// contact is returned unchanged with <c>Created</c> false. Takes the application lock, so two identical calls add one contact.
    /// </summary>
    public async Task<(ContactView Contact, bool Created)> AddContactAsync(long id, ContactInput input, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = Required(input.Name, "Name", 200);
        var role = Optional(input.Role, "Role", 200);
        var relationship = CleanRelationship(input.Relationship);
        var email = CleanEmail(input.Email);
        var linkedIn = CleanLinkedIn(input.LinkedInUrl);
        var note = Optional(input.Note, "Note", 2000);

        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var key = NameKey(name);
        var existing = (await db.ApplicationContacts.AsNoTracking().Where(c => c.ApplicationId == id).OrderBy(c => c.Id).ToListAsync(ct))
            .FirstOrDefault(c => NameKey(c.Name) == key);
        if (existing is not null)
        {
            await tx.CommitAsync(ct);
            return (ToView(existing), false);
        }
        var now = time.GetUtcNow();
        var row = new ApplicationContactRow
        {
            ApplicationId = id, Name = name, Role = role, Relationship = relationship, Email = email, LinkedInUrl = linkedIn, Note = note,
            CreatedAt = now, UpdatedAt = now,
        };
        db.ApplicationContacts.Add(row);
        await db.SaveChangesAsync(ct);
        await LogAsync(db, tool, id, null, $"Added contact {row.Id} ({relationship}) to application {id}", "remove_contact", null, ct);
        await tx.CommitAsync(ct);
        return (ToView(row), true);
    }

    /// <summary>Changes the given fields of a contact of application <paramref name="id"/>; a contact of another application is not found.</summary>
    public async Task<ContactView> UpdateContactAsync(long id, long contactId, ContactUpdate update, string tool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        var clear = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in update.Clear ?? [])
        {
            if (!ContactUpdate.Clearable.Contains(c)) throw new ArgumentException($"Cannot clear \"{c}\"; clearable: {string.Join(", ", ContactUpdate.Clearable)}.");
            clear.Add(c);
        }
        var name = update.Name is null ? null : Required(update.Name, "Name", 200);
        var role = Optional(update.Role, "Role", 200);
        var relationship = update.Relationship is null ? null : CleanRelationship(update.Relationship);
        var email = CleanEmail(update.Email);
        var linkedIn = CleanLinkedIn(update.LinkedInUrl);
        var note = Optional(update.Note, "Note", 2000);
        BothSetAndCleared(role, "role");
        BothSetAndCleared(email, "email");
        BothSetAndCleared(linkedIn, "linkedin_url");
        BothSetAndCleared(note, "note");

        await using var db = NewContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, $"jr-app:{id}", ct);
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var row = await db.ApplicationContacts.SingleOrDefaultAsync(c => c.Id == contactId && c.ApplicationId == id, ct) ?? throw ContactNotFound(id, contactId);
        var previous = ContactValues(row);
        if (name is not null) row.Name = name;
        if (relationship is not null) row.Relationship = relationship;
        row.Role = clear.Contains("role") ? null : role ?? row.Role;
        row.Email = clear.Contains("email") ? null : email ?? row.Email;
        row.LinkedInUrl = clear.Contains("linkedin_url") ? null : linkedIn ?? row.LinkedInUrl;
        row.Note = clear.Contains("note") ? null : note ?? row.Note;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        if (!SameValues(previous, ContactValues(row)))
        {
            await LogAsync(db, tool, id, null, $"Updated contact {contactId} of application {id}", "update_contact", previous, ct);
        }
        await tx.CommitAsync(ct);
        return ToView(row);

        void BothSetAndCleared(string? value, string name)
        {
            if (value is not null && clear.Contains(name)) throw new ArgumentException($"\"{name}\" is both given and cleared.");
        }
    }

    /// <summary>The application's contacts, by name.</summary>
    public async Task<IReadOnlyList<ContactView>> ContactsAsync(long id, CancellationToken ct)
    {
        await using var db = NewContext();
        if (!await db.Applications.AnyAsync(a => a.Id == id, ct)) throw NotFound(id);
        var rows = await db.ApplicationContacts.AsNoTracking().Where(c => c.ApplicationId == id).ToListAsync(ct);
        return rows.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id).Select(ToView).ToList();
    }

    /// <summary>The six contact fields, for the change log.</summary>
    private static Dictionary<string, object?> ContactValues(ApplicationContactRow c) => new()
    {
        ["name"] = c.Name, ["role"] = c.Role, ["relationship"] = c.Relationship, ["email"] = c.Email, ["linkedin_url"] = c.LinkedInUrl, ["note"] = c.Note,
    };

    private static ContactView ToView(ApplicationContactRow c) => new(c.Id, c.Name, c.Role, c.Relationship, c.Email, c.LinkedInUrl, c.Note);

    private static KeyNotFoundException ContactNotFound(long id, long contactId) => new($"Contact {contactId} is not on application {id}.");

    private static string NameKey(string name) => new string(name.Where(ch => !char.IsWhiteSpace(ch)).ToArray()).ToUpperInvariant();

    private static string CleanRelationship(string? value)
    {
        var v = (value ?? "").Trim();
        if (!ContactRelationships.All.Contains(v, StringComparer.Ordinal))
            throw new ArgumentException($"Relationship must be one of: {string.Join(", ", ContactRelationships.All)}.");
        return v;
    }

    private static string? CleanEmail(string? value)
    {
        var v = Optional(value, "Email", 320);
        if (v is null) return null;
        // Quotes, spaces and '?' are valid in some addresses but let free text or a mailto query ride along.
        if (v.Any(ch => ch is '"' or '?' || char.IsWhiteSpace(ch)) || !MailAddress.TryCreate(v, out var address) || address.Address != v) throw new ArgumentException("Email is not an email address.");
        return v;
    }

    private static string? CleanLinkedIn(string? value)
    {
        var v = Optional(value, "LinkedIn URL", 2000);
        if (v is null) return null;
        if (v.Any(char.IsWhiteSpace) || !Uri.TryCreate(v, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException("LinkedIn URL must be an http or https address.");
        return v;
    }
}
