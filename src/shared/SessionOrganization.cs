using System.IO;
using System.Text.Json;

namespace ClaudeTerminal.Host;

/// <summary>
/// Local UI-only organization. Never moves, edits or deletes CLI transcripts.
/// Every agent has its own store, and folders are scoped to a project path.
/// </summary>
public sealed class SessionOrganization
{
    public const string Unfiled = "";
    public const string Bin = "__bin__";

    public const int MaxFolderDepth = 32;

    public sealed record FolderInfo(string Id, string Name)
    {
        public string ParentId { get; init; } = Unfiled;
    }

    public sealed class Placement
    {
        public string FolderId { get; set; } = Unfiled;
        public string PreviousFolderId { get; set; } = Unfiled;
    }

    public sealed class ProjectData
    {
        public List<FolderInfo> Folders { get; set; } = [];
        public Dictionary<string, Placement> Placements { get; set; } = [];
    }

    public sealed class Document
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, ProjectData> Projects { get; set; } = [];
    }

    private readonly string _file;
    private Document _state;

    private SessionOrganization(string file, Document state)
    {
        _file = file;
        _state = state;
    }

    public static SessionOrganization Open(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var data = JsonSerializer.Deserialize<Document>(File.ReadAllText(path));
                if (data is null || data.Version is not (1 or 2) || data.Projects is null)
                    throw new InvalidDataException("Unsupported organization metadata version.");
                foreach (var item in data.Projects.Values)
                {
                    if (item is null || item.Folders is null || item.Placements is null)
                        throw new InvalidDataException("Invalid organization metadata.");
                    try { ValidateTree(item.Folders); }
                    catch (ArgumentException ex) { throw new InvalidDataException("Invalid folder hierarchy.", ex); }
                }
                return new SessionOrganization(path, data);
            }
            catch (JsonException ex)
            {
                // Never overwrite an unreadable user file.
                throw new InvalidDataException("Cannot read organization metadata.", ex);
            }
        }
        return new SessionOrganization(path, new Document());
    }

    public static SessionOrganization ForAgent(string provider)
    {
        if (provider is not ("Claude" or "Codex"))
            throw new ArgumentException("Unsupported provider.", nameof(provider));
        var root = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "PowerShellCustomization");
        return Open(Path.Combine(root, "ai-terminals-" + provider.ToLowerInvariant() + "-folders.json"));
    }

    private static string Key(string project)
        => Path.GetFullPath(project).TrimEnd(Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar).ToUpperInvariant();

    private ProjectData? Find(string project)
        => _state.Projects.TryGetValue(Key(project), out var result) ? result : null;

    private ProjectData Ensure(string project)
    {
        var key = Key(project);
        if (!_state.Projects.TryGetValue(key, out var value))
            _state.Projects[key] = value = new ProjectData();
        return value;
    }

    public IReadOnlyList<FolderInfo> Folders(string project)
        => Find(project)?.Folders.ToArray() ?? [];

    public string FolderOf(string project, string sessionId)
    {
        if (!Guid.TryParse(sessionId, out var parsedId)) return Unfiled;
        sessionId = parsedId.ToString("D");
        var data = Find(project);
        return data is not null && data.Placements.TryGetValue(sessionId, out var placement)
            ? placement.FolderId : Unfiled;
    }

    public FolderInfo Create(string project, string name, string parentId = Unfiled)
    {
        var data = Ensure(project);
        var clean = ValidName(name);
        var folder = new FolderInfo(Guid.NewGuid().ToString("N"), clean) { ParentId = parentId };
        ValidateTree(data.Folders.Append(folder));
        data.Folders.Add(folder);
        Save();
        return folder;
    }

    // Returned in leaf-to-root order; the root sentinel is never included.
    public IReadOnlyList<FolderInfo> Ancestors(string project, string folderId)
    {
        var folders = Folders(project).ToDictionary(x => x.Id, StringComparer.Ordinal);
        return Chain(folders, folderId);
    }

    public string FolderPath(string project, string folderId)
        => string.Join(" / ", Ancestors(project, folderId).Reverse().Select(x => x.Name));

    public bool CanMoveFolder(string project, string id, string parentId)
    {
        var folders = Folders(project);
        var current = folders.FirstOrDefault(x => x.Id == id);
        if (current is null || current.ParentId == parentId) return false;
        try
        {
            ValidateTree(folders.Select(x => x.Id == id ? x with { ParentId = parentId } : x));
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    public void MoveFolder(string project, string id, string parentId)
    {
        var data = Ensure(project);
        var index = data.Folders.FindIndex(x => x.Id == id);
        if (index < 0) throw new ArgumentException("Folder not found.");
        var moved = data.Folders[index] with { ParentId = parentId };
        ValidateTree(data.Folders.Select(x => x.Id == id ? moved : x));
        data.Folders[index] = moved;
        Save();
    }

    private static IReadOnlyList<FolderInfo> Chain(
        IReadOnlyDictionary<string, FolderInfo> folders, string folderId)
    {
        var chain = new List<FolderInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (folderId != Unfiled)
        {
            if (folderId is null || !folders.TryGetValue(folderId, out var folder))
                throw new ArgumentException("Parent folder not found.");
            if (!seen.Add(folderId))
                throw new ArgumentException("Folder hierarchy cannot contain a cycle.");
            chain.Add(folder);
            if (chain.Count > MaxFolderDepth)
                throw new ArgumentException("Maximum folder depth exceeded.");
            folderId = folder.ParentId;
        }
        return chain;
    }

    private static void ValidateTree(IEnumerable<FolderInfo> source)
    {
        var folders = new Dictionary<string, FolderInfo>(StringComparer.Ordinal);
        foreach (var folder in source)
        {
            if (folder is null || string.IsNullOrEmpty(folder.Id) ||
                folder.Id == Bin || folder.ParentId is null ||
                string.IsNullOrWhiteSpace(folder.Name) || !folders.TryAdd(folder.Id, folder))
                throw new ArgumentException("Invalid folder hierarchy.");
        }
        foreach (var siblings in folders.Values.GroupBy(x => x.ParentId))
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in siblings)
                if (!names.Add(folder.Name))
                    throw new ArgumentException("A folder with this name already exists.");
        }
        foreach (var folder in folders.Values)
            Chain(folders, folder.Id);
    }

    public void Rename(string project, string id, string name)
    {
        var data = Ensure(project);
        var current = data.Folders.FindIndex(x => x.Id == id);
        if (current < 0) throw new ArgumentException("Folder not found.");
        var clean = ValidName(name);
        if (data.Folders.Any(x => x.Id != id &&
                                  x.ParentId == data.Folders[current].ParentId &&
                                  x.Name.Equals(clean, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("A folder with this name already exists.");
        data.Folders[current] = data.Folders[current] with { Name = clean };
        Save();
    }

    /// <summary>Removing a virtual folder returns its chats to Unorganized.</summary>
    public void RemoveFolder(string project, string id)
    {
        var data = Ensure(project);
        if (data.Folders.Any(f => f.ParentId == id))
            throw new ArgumentException("Move or remove child folders first.");
        if (data.Folders.RemoveAll(f => f.Id == id) == 0)
            throw new ArgumentException("Folder not found.");
        foreach (var placement in data.Placements.Values)
        {
            if (placement.FolderId == id) placement.FolderId = Unfiled;
            if (placement.PreviousFolderId == id) placement.PreviousFolderId = Unfiled;
        }
        Save();
    }

    public void Move(string project, string sessionId, string destination)
    {
        if (!Guid.TryParse(sessionId, out var parsedId))
            throw new ArgumentException("Invalid session ID.", nameof(sessionId));
        sessionId = parsedId.ToString("D");
        var data = Ensure(project);
        if (destination != Unfiled && destination != Bin &&
            !data.Folders.Any(x => x.Id == destination))
            throw new ArgumentException("Target folder not found.", nameof(destination));
        if (!data.Placements.TryGetValue(sessionId, out var placement))
            data.Placements[sessionId] = placement = new Placement();

        if (destination == Bin && placement.FolderId != Bin)
            placement.PreviousFolderId = placement.FolderId;
        placement.FolderId = destination;
        if (destination == Unfiled)
            data.Placements.Remove(sessionId);
        Save();
    }

    public void Restore(string project, string sessionId)
    {
        if (!Guid.TryParse(sessionId, out var parsedId)) return;
        sessionId = parsedId.ToString("D");
        var data = Find(project);
        if (data is null || !data.Placements.TryGetValue(sessionId, out var placement) ||
            placement.FolderId != Bin) return;
        var previous = placement.PreviousFolderId;
        if (previous != Unfiled && !data.Folders.Any(f => f.Id == previous))
            previous = Unfiled;
        Move(project, sessionId, previous);
    }

    private static string ValidName(string name)
    {
        var clean = name.Trim();
        if (clean.Length is < 1 or > 60 ||
            clean.IndexOfAny(['\r', '\n', '\t']) >= 0)
            throw new ArgumentException("Folder name must contain 1–60 characters on one line.");
        if (new[] { "Bin", "Secchio", "Unorganized", "Non organizzate" }
            .Any(reserved => reserved.Equals(clean, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Reserved folder name.");
        return clean;
    }

    private void Save()
    {
        // A v1 reader must not flatten nested folders on save. Old files
        // remain readable until the first actual hierarchy is persisted.
        if (_state.Version == 1 && _state.Projects.Values.Any(p => p.Folders.Any(f => f.ParentId != Unfiled)))
        {
            // Keep the last flat-format file for manual rollback. Never
            // replace an existing backup or overwrite it on later updates.
            var backup = _file + ".v1.bak";
            if (File.Exists(_file) && !File.Exists(backup))
                File.Copy(_file, backup, overwrite: false);
            _state.Version = 2;
        }
        var parent = Path.GetDirectoryName(_file)!;
        Directory.CreateDirectory(parent);
        var temp = Path.Combine(parent, ".folders-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(_state,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _file, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
