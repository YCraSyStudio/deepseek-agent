using System.Text.Json;
using System.Text.Json.Serialization;
using YCraSy.Agent.Runtime.Model;

namespace YCraSy.Agent.Runtime.Configuration;

// Owned exclusively by the per-account runtime. Never open the VS Code history for writing.
public sealed class ConversationStore : IConversationStore, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        IgnoreReadOnlyProperties = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private sealed record Manifest(Conversation Header, string[] TurnIds);
    private readonly FileStream writer;
    private readonly Dictionary<string, Conversation> memory = new(StringComparer.Ordinal);
    private readonly string directory = Path.Combine(AgentPaths.Home, "runtime-chats-v1");

    public ConversationStore()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("A private Linux service account is required.");
        AgentPaths.EnsureHome();
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (new DirectoryInfo(directory).LinkTarget != null)
            throw new IOException("Invalid conversation directory.");
        writer = new FileStream(Path.Combine(directory, ".writer"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public void Dispose() => writer.Dispose();

    private static string Segment(string path, string generation)
    {
        if (!Guid.TryParseExact(generation, "N", out _)) throw new InvalidDataException("Invalid generation.");
        return path + "." + generation + ".turn";
    }

    private static T Read<T>(string path)
    {
        if (new FileInfo(path).LinkTarget != null) throw new IOException("Invalid history link.");
        using var file = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(file, Json) ?? throw new InvalidDataException("Invalid history record.");
    }

    private string Location(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var value) || value.ToString("N") != id)
            throw new GenerationException("Invalid conversation identifier.");
        return Path.Combine(directory, id + ".json");
    }

    public Conversation? Find(string id)
    {
        if (memory.TryGetValue(id, out var item)) return item;
        var path = Location(id);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).LinkTarget != null) throw new IOException("Invalid conversation file.");
        using var file = File.OpenRead(path);
        using var document = JsonDocument.Parse(file);
        Conversation? chat;
        if (document.RootElement.TryGetProperty("header", out _))
        {
            var manifest = document.Deserialize<Manifest>(Json) ?? throw new InvalidDataException();
            if (manifest.Header.Id != id || manifest.TurnIds.Length > 100_000) throw new InvalidDataException();
            var turns = manifest.TurnIds.Select(generation =>
            {
                var turn = Read<Turn>(Segment(path, generation));
                if (turn.GenerationId != generation) throw new InvalidDataException("Mismatched history segment.");
                return turn;
            }).ToArray();
            chat = manifest.Header with { Turns = turns };
        }
        else chat = document.Deserialize<Conversation>(Json);
        if (chat is not { Version: 1, Turns: not null, Pending: not null } || chat.Id != id ||
            chat.ContextStart < 0 || chat.ContextStart > chat.Turns.Length ||
            chat.Turns.Length + chat.Pending.Length == 0 && chat.Archive is not { Messages.Length: > 0 })
            throw new InvalidDataException("Invalid conversation checkpoint.");
        return chat;
    }

    public IEnumerable<Conversation> List()
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!memory.ContainsKey(id) && Find(id) is { } chat) yield return chat;
        }
        foreach (var chat in memory.Values) yield return chat;
    }

    public void Save(Conversation conversation, bool persistent)
    {
        if (!persistent)
        {
            memory[conversation.Id] = conversation;
            return;
        }
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var path = Location(conversation.Id);
        if (File.Exists(path + ".retired")) throw new GenerationException("A retained archive already uses this identifier.");
        // Turns are immutable. Publish a new manifest only after every referenced segment is durable.
        foreach (var turn in conversation.Turns)
        {
            var segment = Segment(path, turn.GenerationId);
            if (!File.Exists(segment)) Write(segment, turn, false);
        }
        Write(path, new Manifest(conversation with { Turns = [] },
            conversation.Turns.Select(turn => turn.GenerationId).ToArray()), true);
        memory.Remove(conversation.Id);
    }

    private static void Write<T>(string path, T data, bool replace)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                JsonSerializer.Serialize(file, data, Json);
                file.Flush(true);
            }
            File.Move(temp, path, replace);
        }
        finally { File.Delete(temp); }
    }

    public long Size(string id)
    {
        var path = Location(id);
        return new FileInfo(path).Length + Directory.EnumerateFiles(directory, id + ".json.*.turn")
            .Sum(file => new FileInfo(file).Length);
    }

    public bool Retire(string id)
    {
        var path = Location(id);
        if (File.Exists(DraftStore.Location(id))) return false;
        File.Move(path, path + ".retired", false);
        return true;
    }

    public void Delete(string id)
    {
        var path = Location(id);
        if (memory.Remove(id)) return;
        File.Delete(path);
        foreach (var segment in Directory.EnumerateFiles(directory, id + ".json.*.turn"))
            File.Delete(segment);
        File.Delete(DraftStore.Location(id));
    }
}
