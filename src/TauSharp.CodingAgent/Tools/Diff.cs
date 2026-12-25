using System.Text;

namespace TauSharp.CodingAgent;

/// <summary>Line diffs (Myers) for display and as unified patches.</summary>
public static class Diff
{
    /// <summary>One run of equal (' '), removed ('-') or added ('+') lines.</summary>
    public readonly record struct Op(char Kind, int Old, int New, int Count);

    public static List<Op> Lines(string[] a, string[] b)
    {
        int start = 0, ea = a.Length, eb = b.Length;
        while (start < ea && start < eb && a[start] == b[start]) start++;
        while (ea > start && eb > start && a[ea - 1] == b[eb - 1]) { ea--; eb--; }
        var ops = new List<Op>();
        void Add(char k, int o, int n, int c)
        {
            if (c == 0) return;
            if (ops.Count > 0 && ops[^1] is var l && l.Kind == k && (k == '+' || l.Old + l.Count == o) && (k == '-' || l.New + l.Count == n)) ops[^1] = l with { Count = l.Count + c };
            else ops.Add(new(k, o, n, c));
        }
        Add(' ', 0, 0, start);
        int N = ea - start, M = eb - start;
        if (N == 0 || M == 0 || !Myers(a, b, start, N, M, Add)) { Add('-', start, start, N); Add('+', ea, start, M); }
        Add(' ', ea, eb, a.Length - ea);
        return ops;
    }

    static bool Myers(string[] a, string[] b, int off, int N, int M, Action<char, int, int, int> add)
    {
        const int limit = 4000; // beyond this many changed lines a full replacement reads just as well
        var max = Math.Min(N + M, limit);
        var v = new int[2 * max + 3];
        var trace = new List<int[]>();
        var c = max + 1;
        var found = -1;
        for (var d = 0; d <= max && found < 0; d++)
        {
            trace.Add(v[(c - d - 1)..(c + d + 2)]);
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || k != d && v[c + k - 1] < v[c + k + 1] ? v[c + k + 1] : v[c + k - 1] + 1;
                var y = x - k;
                while (x < N && y < M && a[off + x] == b[off + y]) { x++; y++; }
                v[c + k] = x;
                if (x >= N && y >= M) { found = d; break; }
            }
        }
        if (found < 0) return false;
        var back = new List<(char, int, int, int)>();
        int px = N, py = M;
        for (var d = found; d >= 0; d--)
        {
            var t = trace[d]; int At(int k) => t[k + d + 1];
            var k = px - py;
            var prevK = k == -d || k != d && At(k - 1) < At(k + 1) ? k + 1 : k - 1;
            var x0 = d == 0 ? 0 : At(prevK); var y0 = d == 0 ? 0 : x0 - prevK;
            var same = d == 0 ? px : Math.Min(px - x0, py - y0) is var s && s < 0 ? 0 : prevK == k + 1 ? px - x0 : py - y0;
            if (same > 0) back.Add((' ', off + px - same, off + py - same, same));
            px -= same; py -= same;
            if (d == 0) break;
            if (prevK == k + 1) { back.Add(('+', off + px, off + py - 1, 1)); py--; }
            else { back.Add(('-', off + px - 1, off + py, 1)); px--; }
        }
        back.Reverse();
        // Show removals before additions within one change.
        for (var i = 0; i < back.Count;)
        {
            if (back[i].Item1 == ' ') { add(' ', back[i].Item2, back[i].Item3, back[i].Item4); i++; continue; }
            var j = i; while (j < back.Count && back[j].Item1 != ' ') j++;
            var dels = back[i..j].Where(o => o.Item1 == '-').ToList(); var adds = back[i..j].Where(o => o.Item1 == '+').ToList();
            var o0 = back[i].Item2; var n0 = back[i].Item3;
            add('-', o0, n0, dels.Count); add('+', o0 + dels.Count, n0, adds.Count);
            i = j;
        }
        return true;
    }

    static string[] Split(string s) { var l = s.Split('\n'); return l.Length > 0 && l[^1].Length == 0 ? l[..^1] : l; }

    /// <summary>A numbered diff for display and its first changed line in the new text.</summary>
    public static (string Text, int? FirstChanged) Display(string before, string after, int context = 4)
    {
        var a = Split(before); var b = Split(after);
        var w = Math.Max(a.Length, b.Length).ToString().Length;
        var o = new List<string>(); int? first = null;
        var ops = Lines(a, b);
        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            if (op.Kind != ' ')
            {
                first ??= op.New + 1;
                for (var j = 0; j < op.Count; j++) o.Add(op.Kind == '-' ? $"-{(op.Old + j + 1).ToString().PadLeft(w)} {a[op.Old + j]}" : $"+{(op.New + j + 1).ToString().PadLeft(w)} {b[op.New + j]}");
                continue;
            }
            int lead = i > 0 ? context : 0, trail = i < ops.Count - 1 ? context : 0;
            for (var j = 0; j < op.Count; j++)
            {
                if (op.Count > lead + trail && j == lead) { o.Add($" {"".PadLeft(w)} ..."); j = op.Count - trail; if (j >= op.Count) break; }
                o.Add($" {(op.Old + j + 1).ToString().PadLeft(w)} {a[op.Old + j]}");
            }
        }
        return (string.Join('\n', o), first);
    }

    public static string Unified(string path, string before, string after, int context = 4)
    {
        var a = Split(before); var b = Split(after);
        var ops = Lines(a, b).ToList();
        var sb = new StringBuilder($"--- {path}\n+++ {path}\n");
        var changes = Enumerable.Range(0, ops.Count).Where(i => ops[i].Kind != ' ').ToList();
        for (var g = 0; g < changes.Count;)
        {
            var h = g;
            while (h + 1 < changes.Count && (changes[h + 1] == changes[h] + 1 || ops[changes[h] + 1].Count <= context * 2)) h++;
            var body = new List<string>();
            int first = changes[g], lastOp = changes[h];
            var pre = first > 0 ? Math.Min(context, ops[first - 1].Count) : 0;
            var post = lastOp < ops.Count - 1 ? Math.Min(context, ops[lastOp + 1].Count) : 0;
            int os = ops[first].Old - pre, ns = ops[first].New - pre, oc = 0, nc = 0;
            void Line(char k, string s, bool end) { body.Add(k + s); if (k != '+') oc++; if (k != '-') nc++; if (end) body.Add("\\ No newline at end of file"); }
            bool EndA(int i) => i == a.Length - 1 && !before.EndsWith('\n'); bool EndB(int i) => i == b.Length - 1 && !after.EndsWith('\n');
            for (var j = 0; j < pre; j++) Line(' ', a[os + j], false);
            for (var i = first; i <= lastOp; i++)
                for (var j = 0; j < ops[i].Count; j++)
                    if (ops[i].Kind == '+') Line('+', b[ops[i].New + j], EndB(ops[i].New + j)); else Line(ops[i].Kind, a[ops[i].Old + j], EndA(ops[i].Old + j));
            for (var j = 0; j < post; j++) Line(' ', a[ops[lastOp + 1].Old + j], EndA(ops[lastOp + 1].Old + j));
            sb.Append($"@@ -{(oc == 0 ? os : os + 1)},{oc} +{(nc == 0 ? ns : ns + 1)},{nc} @@\n").AppendJoin('\n', body).Append('\n');
            g = h + 1;
        }
        return sb.ToString();
    }
}
