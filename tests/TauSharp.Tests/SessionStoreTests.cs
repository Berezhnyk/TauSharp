using System.Text;

namespace TauSharp.Tests;

public sealed class SessionStoreTests
{
    const string Header = """{"type":"session","version":3,"id":"s","timestamp":"2026-01-01T00:00:00.000Z","cwd":"/"}""";
    static string User(string id, string? parent, string text) =>
        $$"""{"message":{"content":{{JsonValue.Create(text).ToJsonString()}},"timestamp":1,"role":"user"},"type":"message","id":"{{id}}","parentId":{{(parent is null ? "null" : $"\"{parent}\"")}},"timestamp":"2026-01-01T00:00:00.000Z","extra":[1,{"id":"no"}]}""";

    [Fact]
    public void DamagedLinesAreSkippedAndTheRestIsKept()
    {
        using var dir = new TempDir();
        var file = dir["s.jsonl"];
        byte[] text = [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes($"{Header}\r\n\n{User("a", null, "één")}\r\nnot json\n[1]\n{User("b", "a", "bad ")}"), .. "\n{\"type\":\"message\",\"id\":\"c\",\"par"u8];
        text[text.AsSpan().IndexOf("bad "u8) + 3] = 0xff; // Not UTF-8
        File.WriteAllBytes(file, text);

        var s = SessionStore.Open(file);
        Assert.Equal(["a", "b"], s.Entries.Select(e => e.Id));
        Assert.Equal(["één", "bad\ufffd"], s.Context().Messages.Select(m => m.PreviewText()));
        Assert.Equal("a", s.Entries[1].ParentId);
        Assert.Equal(2, s.Entries[0].Raw["extra"]!.AsArray().Count);

        // A new entry starts on a line of its own.
        s.AppendCustom("mine", new JsonObject { ["n"] = 1 });
        Assert.Equal(["a", "b", s.LeafId!], SessionStore.Open(file).Entries.Select(e => e.Id));
    }

    [Fact]
    public void ALargeSessionReadsAsASmallOne()
    {
        using var dir = new TempDir();
        var texts = Enumerable.Range(0, 600).Select(i => $"{i} " + new string('x', 3000)).ToList();
        var file = dir.Write("s.jsonl", Header + "\n" + string.Concat(texts.Select((t, i) => User($"e{i}", i == 0 ? null : $"e{i - 1}", t) + "\n")));
        var s = SessionStore.Open(file);
        Assert.Equal(texts, s.Context().Messages.Select(m => m.PreviewText()));
        // Everyone gets the same message objects.
        Assert.Equal(s.Context().Messages, s.Entries.Select(e => e.Message!), ReferenceEqualityComparer.Instance);
    }

    [Fact]
    public void TheNewestEntryOfAnExtensionIsFound()
    {
        using var dir = new TempDir();
        ISessionView s = SessionStore.Open(dir.Write("s.jsonl", Header + "\n" + User("a", null, "hi") + "\n"));
        Assert.Null(s.LastEntryOf("mine"));
        for (var i = 1; i <= 2; i++) ((SessionStore)s).AppendCustom("mine", new JsonObject { ["n"] = i });
        ((SessionStore)s).AppendCustom("other", new JsonObject());
        Assert.Equal(2, (int)s.LastEntryOf("mine")!["data"]!["n"]!);
    }

    [Fact]
    public void TextInPiecesCanBeReadAtAnyTime()
    {
        var seen = new List<string>();
        var b = new ResponseBuilder(FauxApi.Model(), e => { if (e is BlockDelta) seen.Add(((TextContent)e.Partial.Content[0]).Text); });
        foreach (var piece in (string[])["a", "b", "", "c"]) b.Text(piece);
        Assert.Equal(["a", "ab", "abc"], seen);
        var text = (TextContent)b.Message.Content[0];
        text.Text = "new";
        Assert.Equal("new", text.Text);
        b.Text("!");
        Assert.Equal("new!", text.Text);
    }

    [Fact]
    public void AMessageOfAnUnknownKindIsKept()
    {
        var m = Json.FromNode<Message>(JsonNode.Parse("""{"n":{"role":"user"},"role":"visitor","x":1}"""));
        Assert.Equal(1, (int)Assert.IsType<UnknownMessage>(m).Raw["x"]!);
    }

    [Fact]
    public void AFullModelNameReadsTheListOfItsProviderOnly()
    {
        var registry = new ModelRegistry(new MemoryCredentialStore(), providers: []);
        foreach (var p in (string[])["one", "one/sub"])
            registry.Register(new ProviderDefinition { Id = p, Name = p, ResolveAuth = _ => new("key"), Models = [new() { Id = "m", Provider = p }, new() { Id = "m:high", Provider = p }] });
        (string?, string?, ThinkingLevel?) Find(string name, string? provider = null)
        {
            var (m, thinking, _, _) = ModelResolver.ForCommandLine(registry, name, provider, null, false);
            return (m?.Provider, m?.Id, thinking);
        }
        Assert.Equal(("one", "m", null), Find("ONE/m"));
        Assert.Equal(("one/sub", "m", null), Find("one/sub/m"));
        Assert.Equal(("one", "m:high", null), Find("one/m:high"));
        Assert.Equal(("one", "m", ThinkingLevel.Low), Find("one/m:low"));
        Assert.Equal(("one/sub", "m", null), Find("m", "one/sub"));
    }
}
