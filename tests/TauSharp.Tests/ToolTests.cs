namespace TauSharp.Tests;

public sealed class ToolTests : IAsyncLifetime
{
    Harness _h = null!;
    public async ValueTask InitializeAsync() => _h = await Harness.StartAsync(tools: ["read", "bash", "edit", "write", "grep", "find", "ls"]);
    public ValueTask DisposeAsync() => _h.DisposeAsync();

    /// <summary>Lets the model call a tool and gives back what the model was told.</summary>
    async Task<(string Text, bool Error, ToolResultMessage Raw)> Call(string tool, string args)
    {
        _h.Model.Call(tool, (JsonObject)JsonNode.Parse(args)!).Reply("done");
        await _h.AskAsync("go");
        var r = _h.Session.Messages.OfType<ToolResultMessage>().Last();
        return (r.Content.PlainText(), r.IsError, r);
    }

    [Fact]
    public async Task ReadShowsPartsAndSaysHowToGoOn()
    {
        _h.Dir.Write("project/a.txt", string.Join('\n', Enumerable.Range(1, 3000).Select(i => "line " + i)));
        var all = await Call("read", """{"path":"a.txt"}""");
        Assert.StartsWith("line 1\n", all.Text); Assert.Contains("line 2000", all.Text); Assert.DoesNotContain("line 2001\n", all.Text); Assert.Contains("offset=2001", all.Text);
        var part = await Call("read", """{"path":"a.txt","offset":2999}""");
        Assert.Equal("line 2999\nline 3000", part.Text);
        Assert.True((await Call("read", """{"path":"a.txt","offset":5000}""")).Error);
        Assert.True((await Call("read", """{"path":"missing.txt"}""")).Error);
    }

    [Fact]
    public async Task WriteAndEdit()
    {
        Assert.False((await Call("write", """{"path":"sub/dir/b.cs","content":"class A\n{\n    int x;\n}\n"}""")).Error);
        var edit = await Call("edit", """{"path":"sub/dir/b.cs","edits":[{"oldText":"int x;","newText":"long x;"},{"oldText":"class A","newText":"class B"}]}""");
        Assert.False(edit.Error, edit.Text); Assert.Equal("class B\n{\n    long x;\n}\n", _h.Dir.Read("project/sub/dir/b.cs"));
        Assert.Contains("+", edit.Raw.Details!["diff"]!.GetValue<string>());
        Assert.True((await Call("edit", """{"path":"sub/dir/b.cs","edits":[{"oldText":"nothing","newText":"x"}]}""")).Error);
        // The order in the file does not matter, but overlapping edits do.
        Assert.True((await Call("edit", """{"path":"sub/dir/b.cs","edits":[{"oldText":"class B","newText":"x"},{"oldText":"B\n{","newText":"y"}]}""")).Error);
        Assert.Equal("class B\n{\n    long x;\n}\n", _h.Dir.Read("project/sub/dir/b.cs"));
    }

    [Fact]
    public async Task EditKeepsLineEndingsAndByteOrderMark()
    {
        File.WriteAllBytes(_h.Dir["project/w.txt"], [0xEF, 0xBB, 0xBF, .. "one\r\ntwo\r\nthree\r\n"u8]);
        Assert.False((await Call("edit", """{"path":"w.txt","edits":[{"oldText":"two\nthree","newText":"2\n3"}]}""")).Error);
        Assert.Equal([0xEF, 0xBB, 0xBF, .. "one\r\n2\r\n3\r\n"u8], File.ReadAllBytes(_h.Dir["project/w.txt"]));
    }

    [Fact]
    public async Task ShellReportsOutputExitCodeAndTimeout()
    {
        Assert.Equal("hi\n", (await Call("bash", """{"command":"echo hi"}""")).Text);
        var bad = await Call("bash", """{"command":"echo out; echo err >&2; exit 3"}""");
        Assert.True(bad.Error); Assert.Contains("out", bad.Text); Assert.Contains("err", bad.Text); Assert.Contains("code 3", bad.Text);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var slow = await Call("bash", """{"command":"echo start; sleep 20","timeout":1}""");
        Assert.True(slow.Error); Assert.Contains("start", slow.Text); Assert.Contains("timed out", slow.Text); Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
        var big = await Call("bash", """{"command":"seq 1 5000"}""");
        Assert.EndsWith("5000", big.Text.Split("\n\n[")[0].TrimEnd()); Assert.DoesNotContain("\n2999\n", big.Text);
        var file = big.Raw.Details!["fullOutputPath"]!.GetValue<string>();
        Assert.Contains("\n2999", File.ReadAllText(file).ReplaceLineEndings("\n")); File.Delete(file);
    }

    [Fact]
    public async Task SearchRespectsIgnoreFiles()
    {
        _h.Dir.Write("project/.gitignore", "build/\n*.log\n!keep.log\n"); _h.Dir.Write("project/build/x.cs", "needle"); _h.Dir.Write("project/src/a.cs", "one\nneedle here\nthree");
        _h.Dir.Write("project/src/deep/b.cs", "NEEDLE"); _h.Dir.Write("project/x.log", "needle"); _h.Dir.Write("project/keep.log", "needle"); Directory.CreateDirectory(_h.Dir["project/.git"]);
        var grep = (await Call("grep", """{"pattern":"needle"}""")).Text;
        Assert.Contains("src/a.cs:2: needle here", grep); Assert.Contains("keep.log", grep); Assert.DoesNotContain("build", grep); Assert.DoesNotContain("x.log", grep); Assert.DoesNotContain("b.cs", grep);
        Assert.Contains("deep/b.cs", (await Call("grep", """{"pattern":"needle","ignoreCase":true,"glob":"*.cs"}""")).Text);
        Assert.Contains("src/a.cs-1- one", (await Call("grep", """{"pattern":"needle","context":1,"path":"src"}""")).Text.Replace("a.cs-1-", "src/a.cs-1-").Replace("src/src/", "src/"));
        var find = (await Call("find", """{"pattern":"**/*.cs"}""")).Text.Split('\n').Order().ToList();
        Assert.Equal(["src/a.cs", "src/deep/b.cs"], find);
        Assert.Equal([".git/", ".gitignore", "build/", "keep.log", "src/", "x.log"], (await Call("ls", "{}")).Text.Split('\n').Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task WrongArgumentsAndUnknownToolsAreToldToTheModel()
    {
        var wrong = await Call("read", """{"file":"a"}"""); Assert.True(wrong.Error); Assert.Contains("path", wrong.Text);
        var unknown = await Call("nope", "{}"); Assert.True(unknown.Error); Assert.Contains("not found", unknown.Text);
        // Models often send numbers as text.
        _h.Dir.Write("project/n.txt", "1\n2\n3");
        Assert.Equal("3", (await Call("read", """{"path":"n.txt","offset":"3"}""")).Text);
    }

    [Fact]
    public async Task ReadReturnsImages()
    {
        using (var bmp = new SkiaSharp.SKBitmap(8, 8)) using (var image = SkiaSharp.SKImage.FromBitmap(bmp)) using (var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90)) File.WriteAllBytes(_h.Dir["project/p.dat"], data.ToArray());
        var r = await Call("read", """{"path":"p.dat"}""");
        Assert.Equal("image/png", r.Raw.Content.OfType<ImageContent>().Single().MimeType);
    }
}

public sealed class TextTests
{
    [Theory]
    [InlineData("a\nb\nc\n", "a\nB\nc\n")]
    [InlineData("", "new\n")]
    [InlineData("a\nb\nc\nd\ne\nf", "c\nd\nx\nf\ng")]
    public void DiffsApply(string before, string after)
    {
        // Rebuild both sides from the operations.
        var (a, b) = (before.Split('\n'), after.Split('\n')); var (left, right) = (new List<string>(), new List<string>());
        foreach (var op in Diff.Lines(a, b))
            for (var i = 0; i < op.Count; i++)
            {
                if (op.Kind != '+') left.Add(a[op.Old + i]);
                if (op.Kind != '-') right.Add(b[op.New + i]);
            }
        Assert.Equal(a, left); Assert.Equal(b, right);
    }

    [Fact]
    public void RandomDiffsApply()
    {
        var random = new Random(7);
        for (var n = 0; n < 300; n++)
        {
            string Make() => string.Join('\n', Enumerable.Range(0, random.Next(30)).Select(_ => ((char)('a' + random.Next(5))).ToString()));
            DiffsApply(Make(), Make());
        }
    }

    [Theory]
    [InlineData("*.cs", "src/a.cs", true), InlineData("src/*.cs", "src/a/b.cs", false), InlineData("src/**/*.cs", "src/a/b.cs", true), InlineData("src/**/*.cs", "src/b.cs", true)]
    [InlineData("**/x", "x", true), InlineData("{a,b}.txt", "b.txt", true), InlineData("[ab]?.txt", "a1.txt", true), InlineData("[!ab].txt", "a.txt", false), InlineData("a/**", "a/b/c", true)]
    public void Globs(string glob, string path, bool matches) => Assert.Equal(matches, new Glob(glob, false).IsMatch(path));

    [Fact]
    public void FuzzyEditsToleratesQuotesDashesAndTrailingSpace()
    {
        var (_, after, _) = EditEngine.Apply("say “hi” – now  \nnext\n", [new("say \"hi\" - now\nnext", "bye")], "f");
        Assert.Equal("bye\n", after);
    }

    [Fact]
    public void TruncationKeepsWholeLinesAndCharacters()
    {
        var head = Truncate.Head("aaaa\nbbbb\ncccc", maxBytes: 10); Assert.Equal("aaaa\nbbbb", head.Content);
        var tail = Truncate.Tail("aaaa\nbbbb\ncccc", maxLines: 2); Assert.Equal("bbbb\ncccc", tail.Content);
        var one = Truncate.Tail(new string('é', 100), maxBytes: 51); Assert.DoesNotContain('\uFFFD', one.Content); Assert.True(one.PartialLine);
    }

    [Theory]
    [InlineData("1.2.3", "1.2.4"), InlineData("1.2.3-beta.2", "1.2.3-beta.11"), InlineData("1.2.3-beta", "1.2.3"), InlineData("0.9.9", "1.0.0-alpha")]
    public void VersionsCompare(string low, string high) => Assert.True(SemVer.Parse(low).CompareTo(SemVer.Parse(high)) < 0);

    [Fact]
    public void PromptTemplatesTakeArguments()
    {
        Assert.Equal(["a b", "c", "d\"e"], PromptTemplates.SplitArgs("'a b' c \"d\\\"e\""));
        Assert.Equal("1:a 2:b all:a b c rest:b c two:b", PromptTemplates.Substitute("1:$1 2:$2 all:$@ rest:${@:2} two:${@:2:1}", ["a", "b", "c"]));
    }

    [Fact]
    public void ThemesParseColors()
    {
        Assert.Equal((255, 128, 0), ThemeColor.Parse("#ff8000") is { } c ? (c.R, c.G, c.B) : default);
        Assert.Null(ThemeColor.Parse("nonsense"));
        Assert.Equal("\u001b[38;2;255;128;0m", $"\u001b[{ThemeColor.Parse("#ff8000")!.Value.Sgr(false, true)}m");
        Assert.Equal(Theme.Dark.Colors.Keys.Order(), Theme.Light.Colors.Keys.Order());
    }
}
