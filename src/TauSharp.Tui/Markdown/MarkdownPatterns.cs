using System.Text.RegularExpressions;

namespace TauSharp.Tui;

// The grammar follows marked 18, which pi uses, so that both show the same text in the same way.
// Every pattern starts at the current position: matches run on a slice of the source, where ^ is the slice's start.
internal static partial class MarkdownPatterns
{
    private const string RuleBlock = @" {0,3}(?:(?:-[\t ]*){3,}|(?:_[ \t]*){3,}|(?:\*[ \t]*){3,})(?:\n+|\z)";
    private const string HeadingStart = @" {0,3}#{1,6}(?:\s|\z)";
    private const string FenceStart = @" {0,3}(?:`{3,}(?=[^`\n]*(?:\n|\z))|~~~)[^\n]*(?:\n|\z)";
    private const string BlockTags =
        "address|article|aside|base|basefont|blockquote|body|caption|center|col|colgroup|dd|details|dialog|dir|div|dl|dt|fieldset|figcaption|figure|"
        + "footer|form|frame|frameset|h[1-6]|head|header|hr|html|iframe|legend|li|link|main|menu|menuitem|meta|nav|noframes|ol|optgroup|option|p|param|"
        + "search|section|summary|table|tbody|td|tfoot|th|thead|title|tr|track|ul";
    private const string HtmlStart = "</?(?:" + BlockTags + @")(?: +|\n|/?>)|<(?:script|pre|style|textarea|!--)";
    private const string TableBlock =
        @" *([^\n ].*)\n {0,3}((?:\| *)?:?-+:? *(?:\| *:?-+:? *)*(?:\| *)?)(?:\n((?:(?! *\n|" + RuleBlock + "|" + HeadingStart
        + @"| {0,3}>|(?: {4}| {0,3}\t)[^\n]|" + FenceStart + @"| {0,3}(?:[*+-]|1[.)])[ \t]|" + HtmlStart + @").*(?:\n|\z))*)\n*|\z)";
    private const string ParagraphBlock =
        @"[^\n]+(?:\n(?!" + RuleBlock + "|" + HeadingStart + "| {0,3}>|" + FenceStart + @"| {0,3}(?:[*+-]|1[.)])[ \t]+[^ \t\n]|" + HtmlStart
        + "|" + TableBlock + @"|[ \t]+\n)[^\n]+)*";
    private const string QuotedParagraph =
        @"[^\n]+(?:\n(?!" + RuleBlock + "|" + HeadingStart + "| {0,3}>|" + FenceStart + @"| {0,3}(?:[*+-]|[0-9]{1,9}[.)])(?:[ \t]|\n|\z)|" + HtmlStart
        + @"|[ \t]+\n)[^\n]+)*";
    private const string NotUnderlined =
        @" {0,3}(?:[*+-]|[0-9]{1,9}[.)]) |(?: {4}| {0,3}\t)| {0,3}(?:`{3,}|~{3,})| {0,3}>|" + HeadingStart
        + @"| {0,3}<[^\n>]+>\n| {0,3}\|?(?:[:\- ]*\|)+[:\- ]*\n";
    private const string EndOfHtml = @"(?:(?:\n[ \t]*)+\n|\z)";

    [GeneratedRegex(@"^(?:[ \t]*(?:\n|\z))+")]
    public static partial Regex BlankLines { get; }

    [GeneratedRegex(@"^(?:(?: {4}| {0,3}\t)[^\n]+(?:\n(?:[ \t]*(?:\n|\z))*)?)+")]
    public static partial Regex IndentedCode { get; }

    [GeneratedRegex(@"^(?: {1,4}| {0,3}\t)", RegexOptions.Multiline)]
    public static partial Regex CodeIndent { get; }

    [GeneratedRegex(@"^ {0,3}(`{3,}(?=[^`\n]*(?:\n|\z))|~{3,})([^\n]*)(?:\n|\z)(?:|([\s\S]*?)(?:\n|\z))(?: {0,3}\1[~`]* *(?=\n|\z)|\z)")]
    public static partial Regex Fence { get; }

    [GeneratedRegex(@"^(\s+)```")]
    public static partial Regex IndentedFence { get; }

    [GeneratedRegex(@"^ {0,3}(#{1,6})(?=\s|\z)(.*)(?:\n+|\z)")]
    public static partial Regex Heading { get; }

    [GeneratedRegex("^" + RuleBlock)]
    public static partial Regex Rule { get; }

    [GeneratedRegex("^(?: {0,3}> ?(?:" + QuotedParagraph + @"|[^\n]*)(?:\n|\z))+")]
    public static partial Regex Quote { get; }

    [GeneratedRegex(@"\n {0,3}((?:=+|-+) *)(?=\n|\z)")]
    public static partial Regex QuotedUnderline { get; }

    [GeneratedRegex(@"^ {0,3}>[ \t]?", RegexOptions.Multiline)]
    public static partial Regex QuoteMarker { get; }

    [GeneratedRegex(@"^( {0,3}(?:[*+-]|[0-9]{1,9}[.)]))([ \t][^\n]*?)?(?:\n|\z)")]
    public static partial Regex ListStart { get; }

    [GeneratedRegex(@"^(?:[*+-]|[0-9]{1,9}[.)])(?:[ \t]|\z)")]
    public static partial Regex BulletAtLineStart { get; }

    [GeneratedRegex(@"^(?:(?:- *){3,}|(?:_ *){3,}|(?:\* *){3,})\z")]
    public static partial Regex RuleAtLineStart { get; }

    [GeneratedRegex(@"^<(?:[a-z].*>|!--)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex HtmlAtLineStart { get; }

    [GeneratedRegex(@"\n[ \t]*\n[ \t]*\z")]
    public static partial Regex DoubleBlankEnd { get; }

    [GeneratedRegex(@"\n.*\n")]
    public static partial Regex TwoLineBreaks { get; }

    [GeneratedRegex(@"^\[([ xX])\] +(?=\S)")]
    public static partial Regex TaskMarker { get; }

    [GeneratedRegex(
        @"^ {0,3}(?:<(script|pre|style|textarea)[\s>][\s\S]*?(?:</\1>[^\n]*\n*|\z)"
        + @"|<!--(?:-?>|[\s\S]*?(?:-->|\z))[^\n]*(?:\n+|\z)"
        + @"|<\?[\s\S]*?(?:\?>[^\n]*\n*|\z)"
        + @"|<![A-Z][\s\S]*?(?:>[^\n]*\n*|\z)"
        + @"|<!\[CDATA\[[\s\S]*?(?:\]\]>[^\n]*\n*|\z)"
        + "|</?(?:" + BlockTags + @")(?: +|\n|/?>)[\s\S]*?" + EndOfHtml
        + @"|<(?!script|pre|style|textarea)[a-z][a-z0-9_-]*(?: +[a-z:_][a-z0-9_.:-]*(?: *= *""[^""\n]*""| *= *'[^'\n]*'| *= *[^\s""'=<>`]+)?)*? */?>(?=[ \t]*(?:\n|\z))[\s\S]*?" + EndOfHtml
        + @"|</(?!script|pre|style|textarea)[a-z][a-z0-9_-]*\s*>(?=[ \t]*(?:\n|\z))[\s\S]*?" + EndOfHtml + ")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex Html { get; }

    [GeneratedRegex(
        @"^ {0,3}\[((?!\s*\])(?:\\[\s\S]|[^\[\]\\])+)\]: *(?:\n[ \t]*)?([^<\s][^\s]*|<.*?>)"
        + @"(?:(?: +(?:\n[ \t]*)?| *\n[ \t]*)(?:""(?:\\""?|[^""\\])*""|'[^'\n]*(?:\n[^'\n]+)*\n?'|\([^()]*\)))? *(?:\n+|\z)")]
    public static partial Regex Definition { get; }

    [GeneratedRegex("^" + TableBlock)]
    public static partial Regex Table { get; }

    [GeneratedRegex("^(?!" + NotUnderlined + @")((?:.|\n(?!\s*?\n|" + NotUnderlined + @"))+?)\n {0,3}(=+|-+) *(?:\n+|\z)")]
    public static partial Regex UnderlinedHeading { get; }

    [GeneratedRegex("^" + ParagraphBlock)]
    public static partial Regex Paragraph { get; }

    [GeneratedRegex(@"\n[ \t]*\n")]
    public static partial Regex BlankLine { get; }

    [GeneratedRegex(@"(?:^|\n) {0,3}(?:\$\$|\\\[)")]
    public static partial Regex LatexBlockStart { get; }

    [GeneratedRegex(@"^ {0,3}\$\$[ \t]*\n?([\s\S]*?)\$\$[ \t]*(?:\n|\z)")]
    public static partial Regex DollarBlock { get; }

    [GeneratedRegex(@"^ {0,3}\\\[[ \t]*\n?([\s\S]*?)\\\][ \t]*(?:\n|\z)")]
    public static partial Regex BracketBlock { get; }

    [GeneratedRegex(@"^ {0,3}(\$\$|\\\[)[ \t]*\n?([\s\S]*)\z")]
    public static partial Regex OpenLatexBlock { get; }

    [GeneratedRegex(@"\\[A-Za-z]+|[_^=+*/<>()[\]|±≤≥≠≈∈→⇒∞∫∑√-]")]
    public static partial Regex MathSign { get; }

    [GeneratedRegex(@"^ {0,3}\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*\z")]
    public static partial Regex TableDelimiterRow { get; }

    // ---- Inline ----

    [GeneratedRegex(@"\\([\p{P}\p{S}])")]
    public static partial Regex EscapedPunctuation { get; }

    [GeneratedRegex(
        @"^<!--(?:-?>|[\s\S]*?-->)|^</[a-zA-Z][a-zA-Z0-9_:-]*\s*>"
        + @"|^<[a-zA-Z][a-zA-Z0-9_-]*(?:\s+[a-zA-Z:_][a-zA-Z0-9_.:-]*(?:\s*=\s*""[^""]*""|\s*=\s*'[^']*'|\s*=\s*[^\s""'=<>`]+)?)*?\s*/?>"
        + @"|^<\?[\s\S]*?\?>|^<![a-zA-Z]+\s[\s\S]*?>|^<!\[CDATA\[[\s\S]*?\]\]>")]
    public static partial Regex Tag { get; }

    [GeneratedRegex(@"^<(/?)(?:pre|code|kbd|script)(?:\s|>)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex RawTag { get; }

    private const string LinkLabel = @"(?:\[(?:\\[\s\S]|[^\[\]\\])*\]|\\[\s\S]|`+(?!`)[^`]*?`+(?!`)|``+(?=\])|[^\[\]\\`])*?";
    private const string Reference = @"(?!\s*\])(?:\\[\s\S]|[^\[\]\\])+";

    [GeneratedRegex(
        "^!?\\[(" + LinkLabel + @")\]\(\s*(<(?:\\.|[^\n<>\\])+>|[^ \t\n\x00-\x1f]+|(?=\)))"
        + @"(?:(?:[ \t]+(?:\n[ \t]*)?|\n[ \t]*)(?:""(?:\\""?|[^""\\])*""|'(?:\\'?|[^'\\])*'|\((?:\\\)?|[^)\\])*\)))?\s*\)")]
    public static partial Regex Link { get; }

    [GeneratedRegex("^!?\\[(" + LinkLabel + @")\]\[(" + Reference + @")\]")]
    public static partial Regex ReferenceLink { get; }

    [GeneratedRegex("^!?\\[(" + Reference + @")\](?:\[\])?")]
    public static partial Regex ShortReferenceLink { get; }

    [GeneratedRegex(@"!?\[" + LinkLabel + @"\]\[" + Reference + @"\]|!?\[" + Reference + @"\](?:\[\])?(?!\()")]
    public static partial Regex AnyReference { get; }

    // Links, code and tags, whose content cannot open or close emphasis.
    [GeneratedRegex(
        @"\[(?:[^\[\]`]|(?<a>`+)[^`]+\k<a>(?!`))*?\]\((?:\\[\s\S]|[^\\()]|\((?:\\[\s\S]|[^\\()])*\))*\)"
        + @"|(?<!`)(?<b>`+)[^`]+\k<b>(?!`)|<(?! )[^<>]*?>")]
    public static partial Regex Opaque { get; }

    [GeneratedRegex(@"^(`+)([^`]|[^`][\s\S]*?[^`])\1(?!`)")]
    public static partial Regex CodeSpan { get; }

    [GeneratedRegex(@"^(?: {2,}|\\)\n(?!\s*\z)")]
    public static partial Regex LineBreak { get; }

    // pi accepts only two tildes, so that "~5" and "~/dir" stay text.
    [GeneratedRegex(@"^~~(?=[^\s~])((?:\\.|[^\\])*?(?:\\.|[^\s~\\]))~~(?=[^~]|\z)")]
    public static partial Regex Strikethrough { get; }

    [GeneratedRegex(
        @"^<([a-zA-Z][a-zA-Z0-9+.-]{1,31}:[^\s\x00-\x1f<>]*|[a-zA-Z0-9.!#$%&'*+/=?_`{|}~-]+(@)[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?"
        + @"(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)+(?![-_]))>")]
    public static partial Regex AngleLink { get; }

    [GeneratedRegex(
        @"^((?:[hH][tT][tT][pP][sS]?|[fF][tT][pP])://|www\.)(?:[a-zA-Z0-9\-]+\.?)+[^\s<]*"
        + @"|^[A-Za-z0-9._+-]+(@)[a-zA-Z0-9-_]+(?:\.[a-zA-Z0-9-_]*[a-zA-Z0-9])+(?![-_])")]
    public static partial Regex Url { get; }

    // What remains of a URL without punctuation that ends the sentence around it.
    [GeneratedRegex(@"(?:[^?!.,:;*_'""~()&]+|\([^)]*\)|&(?![a-zA-Z0-9]+;\z)|[?!.,:;*_'""~)]+(?!\z))+")]
    public static partial Regex UrlWithoutEnd { get; }

    [GeneratedRegex(
        @"^(`+|~+|[^`~])(?:(?=[`~])|(?= {2,}\n)|(?=[a-zA-Z0-9.!#$%&'*+/=?_`{|}~-]+@)"
        + @"|[\s\S]*?(?:(?=[\\<!\[`*~_]|[hH][tT][tT][pP][sS]?|[fF][tT][pP]://|www\.|\z)"
        + @"|[^ ](?= {2,}\n)|[^a-zA-Z0-9.!#$%&'*+/=?_`{|}~-](?=[a-zA-Z0-9.!#$%&'*+/=?_`{|}~-]+@)))")]
    public static partial Regex PlainText { get; }

    // Closing delimiters of emphasis. These work on character classes instead of text: "a" is a letter, "." is punctuation, "c" is a
    // CJK character, "z" is a CJK space, and " " is any other space. The delimiters and "~" stand for themselves.
    [GeneratedRegex(
        @"^[^_*]*?__[^_*]*?\*[^_*]*?(?=__)|[^*]+(?=[^*])|[.cz_](\*+)(?=[ z]|\z)|[a~](\*+)(?!\*)(?=[ .cz*_]|\z)|[ .cz_](\*+)(?=[a~])"
        + @"|[ z](\*+)(?!\*)(?=[.cz*_])|[.cz_](\*+)(?!\*)(?=[.cz*_])|[a~](\*+)(?=[a~])")]
    public static partial Regex StarDelimiter { get; }

    [GeneratedRegex(
        @"^[^_*]*?\*\*[^_*]*?_[^_*]*?(?=\*\*)|[^_]+(?=[^_])|[.cz~*](_+)(?=[ z]|\z)|a(_+)(?!_)(?=[ .cz~*_]|\z)|[ .cz~*](_+)(?=a)"
        + @"|[ z](_+)(?!_)(?=[.cz~*_])|[.cz~*](_+)(?!_)(?=[.cz~*_])")]
    public static partial Regex UnderscoreDelimiter { get; }
}
