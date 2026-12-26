using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using TauSharp.Ai;
using TauSharp.Extensibility;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace TauSharp.CodingAgent;

/// <summary>An extension that can be created again for every session.</summary>
/// <param name="Path">File or directory it came from; null for built-in ones.</param>
public sealed record ExtensionFactory(string Name, Func<IExtension> Create, string? Path = null, ResourceSource? Source = null)
{
    /// <summary>Shown to users: a path, or <c>builtin:name</c>.</summary>
    public string Display => Path is null ? "builtin:" + Name : AppPaths.Display(Path);
}

/// <summary>
/// Loads extensions from compiled assemblies, or from C# source that is compiled on first use. Every extension gets its own
/// load context, so its dependencies do not clash with others and a reload picks up new code.
/// </summary>
public sealed class ExtensionLoader(string cacheDir)
{
    sealed class Context(string? main) : AssemblyLoadContext(main, isCollectible: true)
    {
        readonly AssemblyDependencyResolver? _resolver = main is not null && File.Exists(main) ? new(main) : null;
        readonly string? _dir = main is null ? null : System.IO.Path.GetDirectoryName(main);

        protected override Assembly? Load(AssemblyName name)
        {
            // Types of the host must be the same in host and extension.
            if (IsShared(name.Name!)) return null;
            var p = _resolver?.ResolveAssemblyToPath(name) ?? (_dir is null ? null : System.IO.Path.Combine(_dir, name.Name + ".dll"));
            return p is not null && File.Exists(p) ? LoadFile(p) : null;
        }
        protected override IntPtr LoadUnmanagedDll(string name) => _resolver?.ResolveUnmanagedDllToPath(name) is { } p ? LoadUnmanagedDllFromPath(p) : IntPtr.Zero;

        /// <summary>Reads the file into memory, so that it can be replaced while the program runs.</summary>
        public Assembly LoadFile(string path)
        {
            using var dll = new MemoryStream(File.ReadAllBytes(path));
            var pdb = System.IO.Path.ChangeExtension(path, ".pdb");
            if (!File.Exists(pdb)) return LoadFromStream(dll);
            using var symbols = new MemoryStream(File.ReadAllBytes(pdb));
            return LoadFromStream(dll, symbols);
        }
        static readonly HashSet<string> Host = Trusted.Select(p => System.IO.Path.GetFileNameWithoutExtension(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static bool IsShared(string n) => Host.Contains(n);
    }

    static readonly string[] Trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
    static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(() => [.. Trusted.Where(File.Exists).Select(p => MetadataReference.CreateFromFile(p))]);
    readonly Dictionary<string, (string Stamp, List<ExtensionFactory> Factories, Context Context)> _loaded = [];
    readonly Lock _lock = new();

    /// <summary>What extension source can use without writing <c>using</c>.</summary>
    const string GlobalUsings = """
        global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Net.Http; global using System.Text.Json.Nodes;
        global using System.Threading; global using System.Threading.Tasks; global using TauSharp.Agent; global using TauSharp.Ai; global using TauSharp.Extensibility; global using TauSharp.Tui;
        """;

    /// <summary>Extension files and directories directly inside a directory.</summary>
    public static IEnumerable<string> Discover(string dir)
    {
        if (!Directory.Exists(dir)) return [];
        var own = Directory.GetDirectories(dir).Where(d => !Path.GetFileName(d).StartsWith('.') && IsExtensionDirectory(d));
        return Directory.GetFiles(dir, "*.cs").Concat(Directory.GetFiles(dir, "*.dll")).Concat(own).Order(StringComparer.Ordinal);
    }

    public static bool IsExtensionDirectory(string d) => MainAssembly(d) is not null || Sources(d).Any();

    // A directory holds either a built extension, named like the directory, or the source of one.
    static string? MainAssembly(string dir)
    {
        var named = Path.Combine(dir, Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)) + ".dll");
        if (File.Exists(named)) return named;
        var all = Directory.GetFiles(dir, "*.dll");
        return all.Length == 1 ? all[0] : Directory.GetFiles(dir, "*.deps.json") is [var deps] && File.Exists(deps[..^10] + ".dll") ? deps[..^10] + ".dll" : null;
    }

    static IEnumerable<string> Sources(string dir) => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
        .Where(f => !Path.GetRelativePath(dir, f).Split(Path.DirectorySeparatorChar).SkipLast(1).Any(p => p is "bin" or "obj" or "node_modules" || p.StartsWith('.'))).Order(StringComparer.Ordinal);

    /// <summary>Loads the extensions of a file or directory. Unchanged files reuse the code that is already loaded. Throws with the reason on failure.</summary>
    public IReadOnlyList<ExtensionFactory> Load(string path, ResourceSource source)
    {
        path = Path.GetFullPath(path);
        var dll = File.Exists(path) ? path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? path : null : Directory.Exists(path) ? MainAssembly(path) : throw new FileNotFoundException($"Extension not found: {path}");
        var files = dll is not null ? Directory.GetFiles(Path.GetDirectoryName(dll)!, "*.dll") : File.Exists(path) ? [path] : [.. Sources(path)];
        if (files.Length == 0) throw new InvalidOperationException("The directory has no .dll and no .cs files");
        // By content: files from a package keep the time of their archive, which can be the same in the next version.
        var stamp = string.Join('|', files.Select(f => $"{f}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))}"));
        lock (_lock)
        {
            if (_loaded.TryGetValue(path, out var old))
            {
                if (old.Stamp == stamp) return old.Factories;
                old.Context.Unload(); // Collected once no session uses it any more.
                _loaded.Remove(path);
            }
            var context = new Context(dll ?? path);
            var assembly = dll is not null ? context.LoadFile(dll) : context.LoadFile(Compile(path, files));
            Type[] all;
            try { all = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { throw new InvalidOperationException("Could not load types: " + string.Join("; ", e.LoaderExceptions.OfType<Exception>().Select(x => x.Message).Distinct().Take(3)), e); }
            var types = all.Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IExtension).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) is not null).ToList();
            if (types.Count == 0) { context.Unload(); throw new InvalidOperationException("No class with a parameterless constructor implements IExtension"); }
            var name = Path.GetFileNameWithoutExtension(Path.TrimEndingDirectorySeparator(path));
            var factories = types.Select(t => new ExtensionFactory(types.Count == 1 ? name : $"{name}:{t.Name}", () => (IExtension)Activator.CreateInstance(t)!, path, source)).ToList();
            _loaded[path] = (stamp, factories, context);
            return factories;
        }
    }

    /// <summary>Compiles source files into the cache and returns the assembly's path.</summary>
    string Compile(string path, string[] files)
    {
        var texts = files.Select(f => (File: f, Text: File.ReadAllText(f))).ToList();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(typeof(ExtensionLoader).Assembly.ManifestModule.ModuleVersionId + "\0" + typeof(IExtension).Assembly.ManifestModule.ModuleVersionId + "\0" + string.Join('\0', texts.Select(t => t.File + "\0" + t.Text)))))[..32];
        var output = Path.Combine(cacheDir, hash + ".dll");
        if (File.Exists(output)) return output;
        var parse = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None);
        var trees = texts.Select(t => CSharpSyntaxTree.ParseText(SourceText.From(t.Text, Encoding.UTF8), parse, t.File)).Prepend(CSharpSyntaxTree.ParseText(GlobalUsings, parse));
        var compilation = CSharpCompilation.Create("ext_" + hash, trees, References.Value, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true));
        using var dll = new MemoryStream(); using var pdb = new MemoryStream();
        var result = compilation.Emit(dll, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        if (!result.Success)
        {
            var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            throw new InvalidOperationException("Compilation failed:\n" + string.Join('\n', errors.Take(10).Select(d => { var s = d.Location.GetLineSpan(); return $"  {Path.GetFileName(s.Path)}({s.StartLinePosition.Line + 1},{s.StartLinePosition.Character + 1}): {d.Id}: {d.GetMessage()}"; })) + (errors.Count > 10 ? $"\n  and {errors.Count - 10} more" : ""));
        }
        Directory.CreateDirectory(cacheDir);
        // Another process may compile the same file, so write each file under a temporary name first.
        void Put(string to, MemoryStream s) { var t = to + "." + Guid.NewGuid().ToString("N"); File.WriteAllBytes(t, s.ToArray()); File.Move(t, to, true); }
        Put(Path.ChangeExtension(output, ".pdb"), pdb); Put(output, dll);
        return output;
    }
}
