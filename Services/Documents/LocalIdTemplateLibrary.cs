using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Documents;

internal sealed record LocalIdTemplate(Guid Id, string Name, DateTimeOffset UpdatedAt, bool Archived);

internal sealed class LocalIdTemplateLibrary
{
    private readonly string _folder;

    internal LocalIdTemplateLibrary(string serverScope, int? schoolId, string? testRoot = null)
    {
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serverScope + "|" +
            (schoolId?.ToString(CultureInfo.InvariantCulture) ?? "none"))));
        var root = testRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            BrandConfig.StorageFolder, "IdMaker", "Templates");
        _folder = Path.Combine(root, scope);
    }

    internal string Scope => _folder;
    private string DirectoryFor(bool archived) => archived ? Path.Combine(_folder, "Archived") : _folder;

    internal IReadOnlyList<LocalIdTemplate> List(bool archived)
    {
        var folder = DirectoryFor(archived);
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly)
            .Select(path => Describe(path, archived)).OfType<LocalIdTemplate>()
            .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ThenByDescending(x => x.UpdatedAt).ToList();
    }

    internal async Task<IdCardTemplate> ReadAsync(Guid id, bool archived = false)
    {
        var path = Find(id, archived);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 8192, useAsync: true);
        if (stream.Length is <= 0 or > IdCardTemplate.MaxTemplateBytes) throw new InvalidDataException("Invalid template file size.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes);
        var value = JsonSerializer.Deserialize(bytes, IdCardTemplateJson.Default.IdCardTemplate) ?? throw new InvalidDataException("Invalid template.");
        value.Validate();
        return value;
    }

    internal async Task<LocalIdTemplate> SaveAsync(IdCardTemplate layout, string name, Guid? existingId = null)
    {
        // Merge fields are layout bindings, never persisted sample values.
        foreach (var layer in layout.Front.Concat(layout.Back).Where(l => l.Kind != "text")) layer.Text = "";
        layout.Validate();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(layout, IdCardTemplateJson.Default.IdCardTemplate);
        if (bytes.Length > IdCardTemplate.MaxTemplateBytes) throw new InvalidDataException("Template exceeds 20 MB.");
        Directory.CreateDirectory(_folder);
        var path = existingId is { } id ? Find(id, archived: false) : PathFor(Guid.NewGuid(), CleanName(name), false);
        var temp = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, path, overwrite: existingId.HasValue);
            return Describe(path, false) ?? throw new InvalidDataException();
        }
        finally { File.Delete(temp); }
    }

    internal LocalIdTemplate Rename(LocalIdTemplate entry, string name)
    {
        var oldPath = Find(entry.Id, entry.Archived);
        var newPath = PathFor(entry.Id, CleanName(name), entry.Archived);
        // Leave case-only names alone rather than risking a move over the same Windows path.
        if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase)) File.Move(oldPath, newPath);
        else newPath = oldPath;
        return Describe(newPath, entry.Archived) ?? throw new InvalidDataException();
    }

    internal async Task<LocalIdTemplate> DuplicateAsync(LocalIdTemplate entry)
    {
        var layout = await ReadAsync(entry.Id, entry.Archived);
        return await SaveAsync(layout, entry.Name + " (copy)");
    }

    internal LocalIdTemplate SetArchived(LocalIdTemplate entry, bool archived)
    {
        var old = Find(entry.Id, entry.Archived);
        if (entry.Archived == archived) return entry;
        var folder = DirectoryFor(archived);
        Directory.CreateDirectory(folder);
        var next = Path.Combine(folder, Path.GetFileName(old));
        File.Move(old, next);
        return Describe(next, archived) ?? throw new InvalidDataException();
    }

    private string Find(Guid id, bool archived)
    {
        var folder = DirectoryFor(archived);
        if (!Directory.Exists(folder)) throw new FileNotFoundException("Template does not exist.");
        var matches = Directory.EnumerateFiles(folder, id.ToString("N") + "--*.json", SearchOption.TopDirectoryOnly)
            .Where(f => Describe(f, archived)?.Id == id).Take(2).ToList();
        if (matches.Count != 1) throw new FileNotFoundException("Template could not be resolved.");
        return matches[0];
    }

    private string PathFor(Guid id, string name, bool archived) =>
        Path.Combine(DirectoryFor(archived), $"{id:N}--{name}.json");

    private static LocalIdTemplate? Describe(string path, bool archived)
    {
        var file = Path.GetFileNameWithoutExtension(path);
        if (file.Length < 35 || file[32..34] != "--" || !Guid.TryParseExact(file[..32], "N", out var id)) return null;
        return new LocalIdTemplate(id, file[34..], File.GetLastWriteTimeUtc(path), archived);
    }

    private static string CleanName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var filtered = string.Concat(name.Where(c => !char.IsControl(c) && !invalid.Contains(c))).Trim(' ', '.');
        if (filtered.Length > 52)
        {
            var length = char.IsHighSurrogate(filtered[51]) ? 51 : 52;
            filtered = filtered[..length].TrimEnd(' ', '.');
        }
        return string.IsNullOrWhiteSpace(filtered) ? "Student ID template" : filtered;
    }
}