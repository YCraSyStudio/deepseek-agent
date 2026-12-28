using System.Text.Json;
using System.Text.Json.Serialization;
using YCraSy.Agent.Runtime.Model;

namespace YCraSy.Agent.Runtime.Configuration;

// Owned exclusively by the per-account runtime. Never open the VS Code history for writing.
public sealed class ConversationStore : IConversationStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        IgnoreReadOnlyProperties = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private readonly Dictionary<string, Conversation> memory = new(StringComparer.Ordinal);
    private readonly string directory = Path.Combine(AgentPaths.Home, "runtime-chats-v1");

    public ConversationStore()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("A private Linux service account is required.");
        AgentPaths.EnsureHome();
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (new DirectoryInfo(directory).LinkTarget != null)
            throw new IOException("Invalid conversation directory.");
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
        var chat = JsonSerializer.Deserialize<Conversation>(file, Json);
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
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                JsonSerializer.Serialize(file, conversation, Json);
                file.Flush(true);
            }
            File.Move(temp, path, true);
            memory.Remove(conversation.Id);
        }
        finally { File.Delete(temp); }
    }

    public void Delete(string id)
    {
        File.Delete(Location(id));
        File.Delete(DraftStore.Location(id));
        memory.Remove(id);
    }
}
