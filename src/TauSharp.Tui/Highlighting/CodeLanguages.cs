using System.Collections.Concurrent;

namespace TauSharp.Tui;

/// <summary>The languages that <see cref="CodeHighlighter"/> knows. A language that is registered later replaces one with the same name.</summary>
public static class CodeLanguages
{
    private static readonly CodeString DoubleQuotes = new("\"", "\"");
    private static readonly CodeString SingleQuotes = new("'", "'");
    private static readonly CodeString Backticks = new("`", "`", Multiline: true);
    private static readonly CodeString TripleDoubleQuotes = new("\"\"\"", "\"\"\"", Multiline: true);
    private static readonly CodeString TripleSingleQuotes = new("'''", "'''", Multiline: true);
    private static readonly (string, string)[] CComments = [("/*", "*/")];

    private static readonly ConcurrentDictionary<string, CodeLanguage> s_languages = new(StringComparer.OrdinalIgnoreCase);

    public static void Register(CodeLanguage language)
    {
        foreach (var name in language.Names) s_languages[name] = language;
    }

    /// <summary>The main name of every language.</summary>
    public static IReadOnlyList<string> Names => [.. s_languages.Values.Select(language => language.Names[0]).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>The language with this name or file extension. Only the first word counts, so that a fence can say more.</summary>
    public static CodeLanguage? Find(string? name)
    {
        if (name is null) return null;
        var span = name.AsSpan().Trim();
        var end = span.IndexOfAny(" ,{:\t");
        if (end >= 0) span = span[..end];
        return s_languages.GetValueOrDefault(span.ToString());
    }

    /// <summary>The name of the language of a file, or null if it is not known.</summary>
    public static string? NameForPath(string path)
    {
        var file = Path.GetFileName(path.Replace('\\', '/'));
        if (s_languages.TryGetValue(file, out var byName)) return byName.Names[0];
        var extension = Path.GetExtension(file);
        return extension.Length > 1 && s_languages.TryGetValue(extension[1..], out var language) ? language.Names[0] : null;
    }

    static CodeLanguages()
    {
        const string CWords = "break case continue default do else enum extern for goto if inline return sizeof static struct switch typedef union volatile while const register";
        const string CTypes = "void char short int long float double signed unsigned bool size_t ssize_t int8_t int16_t int32_t int64_t uint8_t uint16_t uint32_t uint64_t FILE";
        const string JsWords = "as async await break case catch class const continue debugger default delete do else export extends finally for from function get if import in "
            + "instanceof let new of return set static super switch this throw try typeof var void while with yield true false null undefined NaN Infinity";

        CodeLanguage[] languages =
        [
            new("csharp", "cs", "c#", "csx", "cake")
            {
                Keywords = "abstract as async await base break case catch checked class const continue default delegate do else enum event explicit extern false field file "
                    + "finally fixed for foreach get global goto if implicit in init interface internal is lock nameof namespace new not notnull null operator or out override "
                    + "params partial private protected public readonly record ref required return scoped sealed set sizeof stackalloc static struct switch this throw true try "
                    + "typeof unchecked unmanaged unsafe using value var virtual void volatile when where while with yield and extension",
                Types = "bool byte char decimal double dynamic float int long nint nuint object sbyte short string uint ulong ushort",
                LineComments = ["//"],
                BlockComments = CComments,
                Strings = [new("$\"\"\"", "\"\"\"", '\0', true), new("\"\"\"", "\"\"\"", '\0', true), new("$@\"", "\"", '"', true), new("@\"", "\"", '"', true), new("$\"", "\""), DoubleQuotes, SingleQuotes],
                KeywordPrefixes = "#",
            },
            new("typescript", "ts", "tsx", "mts", "cts")
            {
                Keywords = JsWords + " abstract any asserts declare enum implements infer interface is keyof module namespace never override private protected public readonly satisfies type unique unknown using accessor",
                Types = "string number boolean object symbol bigint",
                LineComments = ["//"], BlockComments = CComments, Strings = [DoubleQuotes, SingleQuotes, Backticks], KeywordPrefixes = "@", WordCharacters = "$",
            },
            new("javascript", "js", "jsx", "mjs", "cjs", "node")
            {
                Keywords = JsWords, LineComments = ["//"], BlockComments = CComments, Strings = [DoubleQuotes, SingleQuotes, Backticks], KeywordPrefixes = "@", WordCharacters = "$",
            },
            new("python", "py", "pyi", "pyw", "python3")
            {
                Keywords = "and as assert async await break case class continue def del elif else except finally for from global if import in is lambda match nonlocal not or pass raise return try while with yield True False None self cls",
                Types = "int float str bool bytes list dict set tuple object type complex frozenset",
                LineComments = ["#"],
                Strings = [.. from prefix in (string[])["", "f", "r", "b", "rb", "fr"] from rule in (CodeString[])[TripleDoubleQuotes, TripleSingleQuotes, DoubleQuotes, SingleQuotes] select rule with { Open = prefix + rule.Open }],
                KeywordPrefixes = "@",
            },
            new("java", "jav")
            {
                Keywords = "abstract assert break case catch class const continue default do else enum extends final finally for goto if implements import instanceof interface native new non-sealed package permits private protected public record return sealed static strictfp super switch synchronized this throw throws transient try var void volatile while yield true false null",
                Types = "boolean byte char double float int long short", LineComments = ["//"], BlockComments = CComments, Strings = [TripleDoubleQuotes, DoubleQuotes, SingleQuotes], KeywordPrefixes = "@",
            },
            new("kotlin", "kt", "kts")
            {
                Keywords = "abstract actual annotation as break by catch class companion const constructor continue crossinline data do else enum expect external final finally for fun get if import in infix init inline inner interface internal is lateinit noinline object open operator out override package private protected public reified return sealed set super suspend tailrec this throw try typealias val var vararg when where while true false null",
                LineComments = ["//"], BlockComments = CComments, Strings = [TripleDoubleQuotes, DoubleQuotes, SingleQuotes], KeywordPrefixes = "@",
            },
            new("swift")
            {
                Keywords = "actor any as associatedtype async await break case catch class continue convenience default defer deinit do dynamic else enum extension fallthrough false fileprivate final for func get guard if import in indirect init inout internal is lazy let mutating nil nonisolated open operator override precedencegroup private protocol public repeat required rethrows return self Self set some static struct subscript super switch throw throws true try typealias unowned var weak where while",
                LineComments = ["//"], BlockComments = CComments, Strings = [TripleDoubleQuotes, DoubleQuotes], KeywordPrefixes = "@#",
            },
            new("go", "golang")
            {
                Keywords = "break case chan const continue default defer else fallthrough for func go goto if import interface map package range return select struct switch type var true false nil iota",
                Types = "any bool byte comparable complex64 complex128 error float32 float64 int int8 int16 int32 int64 rune string uint uint8 uint16 uint32 uint64 uintptr",
                LineComments = ["//"], BlockComments = CComments, Strings = [DoubleQuotes, SingleQuotes, Backticks with { Escape = '\0' }],
            },
            new("rust", "rs")
            {
                Keywords = "as async await break const continue crate dyn else enum extern false fn for if impl in let loop match mod move mut pub ref return self Self static struct super trait true type union unsafe use where while",
                Types = "bool char f32 f64 i8 i16 i32 i64 i128 isize str u8 u16 u32 u64 u128 usize",
                LineComments = ["//"], BlockComments = CComments, Strings = [new("r#\"", "\"#", '\0', true), DoubleQuotes with { Multiline = true }],
            },
            new("c", "h")
            {
                Keywords = CWords + " auto NULL true false", Types = CTypes, CapitalizedTypes = false, LineComments = ["//"], BlockComments = CComments, KeywordPrefixes = "#",
            },
            new("cpp", "c++", "cc", "cxx", "hpp", "hh", "hxx", "ino", "cu", "cuda")
            {
                Keywords = CWords + " alignas alignof and auto catch class concept consteval constexpr constinit const_cast co_await co_return co_yield decltype delete dynamic_cast explicit export false final friend mutable namespace new noexcept not nullptr operator or override private protected public reinterpret_cast requires static_assert static_cast template this thread_local throw true try typeid typename using virtual",
                Types = CTypes + " string vector map set pair wchar_t auto", LineComments = ["//"], BlockComments = CComments, KeywordPrefixes = "#",
            },
            new("php", "php8", "phtml")
            {
                Keywords = "abstract and array as break callable case catch class clone const continue declare default do echo else elseif empty enum extends final finally fn for foreach function global goto if implements include include_once instanceof insteadof interface isset list match namespace new or print private protected public readonly require require_once return static switch throw trait try unset use var while xor yield true false null self parent",
                Types = "bool float int iterable mixed object string void", LineComments = ["//", "#"], BlockComments = CComments, VariablePrefixes = "$",
            },
            new("ruby", "rb", "gemspec", "rake", "gemfile", "rakefile")
            {
                Keywords = "alias and begin break case class def defined? do else elsif end ensure extend false for if in include module next nil not or private protected public raise redo require require_relative rescue retry return self super then true undef unless until when while yield attr_accessor attr_reader attr_writer",
                LineComments = ["#"], BlockComments = [("=begin", "=end")], VariablePrefixes = "@$", WordCharacters = "?",
            },
            new("bash", "sh", "shell", "zsh", "fish", "ksh", "console", "shellscript", "bashrc", ".bashrc", ".zshrc")
            {
                Keywords = "if then else elif fi case esac for select while until do done in function time return exit break continue export local readonly declare unset alias set shift source trap eval exec cd echo test true false sudo",
                CapitalizedTypes = false, LineComments = ["#"], Strings = [DoubleQuotes with { Multiline = true }, new("'", "'", '\0', true)], VariablePrefixes = "$", WordCharacters = "-",
            },
            new("powershell", "ps1", "pwsh", "psm1", "psd1", "ps")
            {
                Keywords = "begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach from function if in param process return static switch throw trap try until using while",
                IgnoreCase = true, CapitalizedTypes = false, LineComments = ["#"], BlockComments = [("<#", "#>")],
                Strings = [new("@\"", "\"@", '\0', true), new("@'", "'@", '\0', true), new("\"", "\"", '`', true), new("'", "'", '\'', true)], VariablePrefixes = "$", WordCharacters = "-",
            },
            new("batch", "bat", "cmd", "dos")
            {
                Keywords = "call cd choice cls copy del do echo else endlocal errorlevel exist exit for goto if in mkdir move not off on pause popd pushd rmdir set setlocal shift start", IgnoreCase = true, CapitalizedTypes = false,
                LineComments = ["::", "rem ", "REM "], Strings = [DoubleQuotes with { Escape = '\0' }, new("%", "%", '\0')],
            },
            new("sql", "mysql", "pgsql", "postgres", "postgresql", "sqlite", "tsql", "plsql")
            {
                Keywords = "add all alter and any as asc begin between by cascade case check column commit constraint create cross database default delete desc distinct drop else end except exists explain false foreign from full function grant group having if in index inner insert intersect into is join key left like limit materialized natural not null offset on or order outer over partition primary procedure references replace returning revoke right rollback row rows schema select set table then to transaction trigger true truncate union unique update using values view when where window with",
                Types = "bigint binary bit blob bool boolean bytea char date datetime decimal double float int integer interval json jsonb money numeric nvarchar real serial smallint text time timestamp timestamptz tinyint uuid varbinary varchar",
                IgnoreCase = true, CapitalizedTypes = false, LineComments = ["--"], BlockComments = CComments, Strings = [new("'", "'", '\'', true), DoubleQuotes],
            },
            new("lua")
            {
                Keywords = "and break do else elseif end false for function goto if in local nil not or repeat return then true until while", CapitalizedTypes = false,
                LineComments = ["-- ", "--\n", "---"], BlockComments = [("--[[", "]]")], Strings = [new("[[", "]]", '\0', true), DoubleQuotes, SingleQuotes],
            },
            new("fsharp", "fs", "f#", "fsx", "fsi")
            {
                Keywords = "abstract and as assert async base begin class default delegate do done downcast downto elif else end exception extern false finally fixed for fun function global if in inherit inline interface internal lazy let match member module mutable namespace new not null of open or override private public rec return sig static struct task then to true try type upcast use val void when while with yield",
                Types = "bool byte char decimal double float float32 int int64 list option seq string unit obj", LineComments = ["//"], BlockComments = [("(*", "*)")], Strings = [TripleDoubleQuotes, DoubleQuotes],
            },
            new("vb", "vbnet", "vba")
            {
                Keywords = "AddHandler And AndAlso As ByRef ByVal Call Case Catch Class Const Continue Dim Do Each Else ElseIf End Enum Event Exit False Finally For Friend Function Get Handles If Implements Imports In Inherits Interface Is IsNot Let Loop Me Mod Module MustInherit MustOverride MyBase Namespace New Next Not Nothing Of On Operator Option Optional Or OrElse Overridable Overrides ParamArray Partial Private Property Protected Public RaiseEvent ReadOnly Return Select Set Shared Static Step Stop Structure Sub Then Throw To True Try Until Using When While With WriteOnly Xor",
                Types = "Boolean Byte Char Date Decimal Double Integer Long Object Short Single String", IgnoreCase = true, LineComments = ["'"], Strings = [new("\"", "\"", '"')],
            },
            new("scala", "sc", "sbt")
            {
                Keywords = "abstract case catch class def derives do else end enum export extends extension false final finally for given if implicit import inline lazy match new null object opaque override package private protected return sealed super then this throw trait transparent true try type using val var while with yield",
                LineComments = ["//"], BlockComments = CComments, Strings = [TripleDoubleQuotes, DoubleQuotes, SingleQuotes], KeywordPrefixes = "@",
            },
            new("dart")
            {
                Keywords = "abstract as assert async await base break case catch class const continue covariant default deferred do dynamic else enum export extends extension external factory false final finally for get hide if implements import in interface is late library mixin new null on operator part required rethrow return sealed set show static super switch sync this throw true try typedef var void when while with yield",
                Types = "bool double int num", LineComments = ["//"], BlockComments = CComments, Strings = [TripleDoubleQuotes, TripleSingleQuotes, DoubleQuotes, SingleQuotes], KeywordPrefixes = "@",
            },
            new("zig")
            {
                Keywords = "align allowzero and anyframe anytype asm async await break callconv catch comptime const continue defer else enum errdefer error export extern false fn for if inline linksection noalias noinline nosuspend null opaque or orelse packed pub resume return struct suspend switch test threadlocal true try undefined union unreachable usingnamespace var volatile while",
                Types = "bool f16 f32 f64 i8 i16 i32 i64 isize type u8 u16 u32 u64 usize void", LineComments = ["//"], KeywordPrefixes = "@",
            },
            new("elixir", "ex", "exs")
            {
                Keywords = "after alias and case catch cond def defexception defimpl defmacro defmodule defp defprotocol defstruct do else end false fn for if import in nil not or quote raise receive require rescue true try unless unquote use when with", LineComments = ["#"],
                Strings = [TripleDoubleQuotes, DoubleQuotes, SingleQuotes], KeywordPrefixes = "@", WordCharacters = "?!",
            },
            new("haskell", "hs")
            {
                Keywords = "case class data default deriving do else family forall foreign if import in infix infixl infixr instance let module newtype of qualified then type where", LineComments = ["--"], BlockComments = [("{-", "-}")], WordCharacters = "'", Strings = [DoubleQuotes, SingleQuotes],
            },
            new("perl", "pl", "pm")
            {
                Keywords = "and cmp continue die do else elsif eq for foreach ge gt if last le lt local my ne next no not or our package print redo require return sub undef unless until use while xor", CapitalizedTypes = false, LineComments = ["#"], VariablePrefixes = "$@%",
            },
            new("r")
            {
                Keywords = "break else for function if in next repeat return while TRUE FALSE NULL NA NaN Inf library require", CapitalizedTypes = false, LineComments = ["#"], WordCharacters = ".",
            },
            new("julia", "jl")
            {
                Keywords = "abstract baremodule begin break catch const continue do else elseif end export false finally for function global if import in let local macro module mutable nothing primitive quote return struct true try type using where while", LineComments = ["#"], BlockComments = [("#=", "=#")], Strings = [TripleDoubleQuotes, DoubleQuotes, SingleQuotes], KeywordPrefixes = "@", WordCharacters = "!",
            },
            new("clojure", "clj", "cljs", "edn", "lisp", "el", "scheme", "scm", "racket")
            {
                Keywords = "and case cond def defmacro defmethod defmulti defn defn- defprotocol defrecord defun define do false fn if if-let lambda let loop nil not ns or quote recur require true when when-let", LineComments = [";"], CapitalizedTypes = false, Strings = [DoubleQuotes with { Multiline = true }], WordCharacters = "-?!*>",
            },
            new("dockerfile", "docker", "containerfile")
            {
                Keywords = "FROM AS RUN CMD LABEL EXPOSE ENV ADD COPY ENTRYPOINT VOLUME USER WORKDIR ARG ONBUILD STOPSIGNAL HEALTHCHECK SHELL", CapitalizedTypes = false, LineComments = ["#"], VariablePrefixes = "$", WordCharacters = "-",
            },
            new("makefile", "make", "mk", "gnumakefile")
            {
                Keywords = "define else endef endif export ifdef ifeq ifndef ifneq include override unexport", CapitalizedTypes = false, LineComments = ["#"], VariablePrefixes = "$", WordCharacters = "-",
            },
            new("cmake", "cmakelists.txt")
            {
                Keywords = "if elseif else endif foreach endforeach while endwhile function endfunction macro endmacro return include ON OFF TRUE FALSE AND OR NOT", IgnoreCase = true, CapitalizedTypes = false, LineComments = ["#"], Strings = [DoubleQuotes with { Multiline = true }], VariablePrefixes = "$",
            },
            new("nix")
            {
                Keywords = "assert else false if import in inherit let null or rec then true with", CapitalizedTypes = false, LineComments = ["#"], BlockComments = CComments, Strings = [new("''", "''", '\0', true), DoubleQuotes with { Multiline = true }], WordCharacters = "-",
            },
            new("hcl", "tf", "terraform", "tfvars")
            {
                Keywords = "data dynamic false for for_each if in locals module null output provider resource terraform true variable", LineComments = ["#", "//"], BlockComments = CComments, CapitalizedTypes = false, Types = "string number bool list map set object any", WordCharacters = "-", Strings = [DoubleQuotes],
            },
            new("graphql", "gql")
            {
                Keywords = "directive enum extend false fragment implements input interface mutation null on query repeatable scalar schema subscription true type union", LineComments = ["#"], Strings = [TripleDoubleQuotes, DoubleQuotes], VariablePrefixes = "$", KeywordPrefixes = "@",
            },
            new("protobuf", "proto")
            {
                Keywords = "enum extend extensions false import map message oneof option optional package public repeated required reserved returns rpc service stream syntax to true", Types = "bool bytes double fixed32 fixed64 float int32 int64 sint32 sint64 string uint32 uint64", LineComments = ["//"], BlockComments = CComments,
            },
            new("latex", "tex")
            {
                CapitalizedTypes = false, LineComments = ["%"], KeywordPrefixes = "\\", Strings = [new("$", "$")],
            },
            new PatternLanguage(LanguagePatterns.Json, "json", "jsonc", "json5", "jsonl", "webmanifest", "ipynb"),
            new PatternLanguage(LanguagePatterns.Yaml, "yaml", "yml"),
            new PatternLanguage(LanguagePatterns.Toml, "toml", "ini", "cfg", "conf", "properties", "editorconfig", "env", ".env"),
            new PatternLanguage(LanguagePatterns.Markup, "html", "xml", "htm", "xhtml", "svg", "vue", "svelte", "xaml", "axaml", "csproj", "fsproj", "props", "targets", "slnx", "razor", "cshtml", "plist", "xsd", "xsl", "rss"),
            new PatternLanguage(LanguagePatterns.Css, "css", "scss", "less", "sass"),
            new PatternLanguage(LanguagePatterns.Diff, "diff", "patch"),
            new PatternLanguage(LanguagePatterns.Markdown, "markdown", "md", "mdx"),
        ];
        foreach (var language in languages) Register(language);
    }
}
