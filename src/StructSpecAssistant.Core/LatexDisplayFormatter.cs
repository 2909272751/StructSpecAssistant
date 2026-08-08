using System.Collections.Generic;
using System.Text;

namespace StructSpecAssistant.Core;

/// <summary>
/// 把 AI 输出的 LaTeX 表达式转换为可读的 Unicode 数学文本。
/// 纯函数、无 WPF 依赖，便于 Core 单测。覆盖常见分式（含嵌套）、上下标、
/// 希腊字母、乘号、比较符与括号；转换失败或遇到未知命令时保留可读内容而非吞掉。
/// </summary>
public static class LatexDisplayFormatter
{
    /// <summary>把一段 LaTeX 转为可显示的 Unicode 数学文本。</summary>
    public static string ToDisplay(string? latex)
    {
        if (string.IsNullOrWhiteSpace(latex)) return latex ?? string.Empty;
        var sb = new StringBuilder(latex.Length);
        var i = 0;
        while (i < latex.Length)
        {
            var c = latex[i];
            switch (c)
            {
                case '\\':
                    i = ReadCommand(latex, i, sb);
                    break;
                case '^':
                case '_':
                    i = ReadScript(latex, i, c, sb);
                    break;
                case '{':
                    if (TryReadBraceGroup(latex, ref i, out var group)) sb.Append(ToDisplay(group));
                    else i++;
                    break;
                case '}':
                    i++;
                    break;
                default:
                    sb.Append(c);
                    i++;
                    break;
            }
        }
        return sb.ToString().Trim();
    }

    private static int ReadCommand(string s, int i, StringBuilder sb)
    {
        var j = i + 1;
        while (j < s.Length && char.IsLetter(s[j])) j++;
        if (j == i + 1)
        {
            // 单符号命令，如 \cdot \times \{ \left. 等。
            if (j < s.Length)
            {
                var sym = s[j];
                switch (sym)
                {
                    case '{': sb.Append('{'); return j + 1;
                    case '}': sb.Append('}'); return j + 1;
                    case '(': sb.Append('('); return j + 1;
                    case ')': sb.Append(')'); return j + 1;
                    case '[': sb.Append('['); return j + 1;
                    case ']': sb.Append(']'); return j + 1;
                    case '|': sb.Append('|'); return j + 1;
                    case '\\': sb.Append('\\'); return j + 1;
                    case '_': sb.Append('_'); return j + 1;
                    case '^': sb.Append('^'); return j + 1;
                    case ' ': sb.Append(' '); return j + 1;
                    case ',': sb.Append(' '); return j + 1;
                    case ';': sb.Append(' '); return j + 1;
                    case ':': sb.Append(' '); return j + 1;
                    case '!': return j + 1;
                    case '%': sb.Append('%'); return j + 1;
                    case '&': sb.Append('&'); return j + 1;
                    case '#': sb.Append('#'); return j + 1;
                    case '$': sb.Append('$'); return j + 1;
                    case '*': sb.Append('*'); return j + 1;
                }
            }
            return j; // 无法识别的孤立反斜杠，丢弃以免干扰显示。
        }

        var name = s[(i + 1)..j];
        return ReadNamedCommand(s, j, name, sb);
    }

    private static int ReadNamedCommand(string s, int j, string name, StringBuilder sb)
    {
        switch (name)
        {
            case "frac":
            case "dfrac":
            case "tfrac":
            case "cfrac":
            {
                var k = j;
                if (TryReadBraceGroup(s, ref k, out var numerator) && TryReadBraceGroup(s, ref k, out var denominator))
                {
                    sb.Append('(').Append(ToDisplay(numerator)).Append(")/(").Append(ToDisplay(denominator)).Append(')');
                    return k;
                }
                sb.Append(name);
                return j;
            }

            case "sqrt":
            {
                var k = j;
                string? power = null;
                if (k < s.Length && s[k] == '[')
                {
                    var close = s.IndexOf(']', k + 1);
                    if (close > k) { power = s[(k + 1)..close]; k = close + 1; }
                }
                if (TryReadBraceGroup(s, ref k, out var radicand))
                {
                    if (power is not null) sb.Append("√[").Append(ToDisplay(power)).Append(']');
                    else sb.Append('√');
                    sb.Append('(').Append(ToDisplay(radicand)).Append(')');
                    return k;
                }
                sb.Append("√");
                return j;
            }

            case "text":
            case "mathrm":
            case "mathit":
            case "mathbf":
            case "mathsf":
            case "mathtt":
            case "operatorname":
            case "mbox":
            {
                var k = j;
                if (TryReadBraceGroup(s, ref k, out var content))
                {
                    sb.Append(content); // 文本原样保留，便于可读/复制。
                    return k;
                }
                return j;
            }

            case "left":
            case "right":
            {
                // 跳过定界符限定词，保留紧随其后的括号（( ) [ ] { } | .）。
                if (j < s.Length)
                {
                    var d = s[j];
                    if (d == '\\')
                    {
                        var k = j + 1;
                        if (k < s.Length && char.IsLetter(s[k])) return k + 1;
                        return k;
                    }
                    if (d is not '.') sb.Append(d);
                    return j + 1;
                }
                return j;
            }

            default:
                sb.Append(Symbols.TryGetValue(name, out var unicode) ? unicode : name);
                return j;
        }
    }

    private static int ReadScript(string s, int i, char kind, StringBuilder sb)
    {
        var j = i + 1;
        string content;
        if (j < s.Length && s[j] == '{')
        {
            if (!TryReadBraceGroup(s, ref j, out content)) content = string.Empty;
        }
        else
        {
            content = j < s.Length ? s[j].ToString() : string.Empty;
            if (content.Length > 0) j++;
        }
        if (content.Length == 0) return i + 1;
        if (kind == '^') sb.Append(ToSuperscript(content));
        else sb.Append(ToSubscript(content));
        return j;
    }

    private static string ToSuperscript(string value) =>
        value.Length == 1 && SuperscriptMap.TryGetValue(value[0], out var mapped)
            ? mapped
            : $"^({ToDisplay(value)})";

    private static string ToSubscript(string value) =>
        value.Length == 1 && SubscriptMap.TryGetValue(value[0], out var mapped)
            ? mapped
            : $"_{(ToDisplay(value))}";

    private static bool TryReadBraceGroup(string s, ref int i, out string content)
    {
        content = string.Empty;
        var start = i;
        if (start >= s.Length || s[start] != '{') return false;
        var depth = 0;
        var k = start;
        while (k < s.Length)
        {
            var c = s[k];
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    content = s[(start + 1)..k];
                    i = k + 1;
                    return true;
                }
            }
            k++;
        }
        i = start;
        return false;
    }

    private static readonly Dictionary<char, string> SuperscriptMap = new()
    {
        ['0'] = "⁰", ['1'] = "¹", ['2'] = "²", ['3'] = "³", ['4'] = "⁴",
        ['5'] = "⁵", ['6'] = "⁶", ['7'] = "⁷", ['8'] = "⁸", ['9'] = "⁹",
        ['+'] = "⁺", ['-'] = "⁻", ['='] = "⁼", ['('] = "⁽", [')'] = "⁾",
        ['n'] = "ⁿ", ['i'] = "ⁱ"
    };

    private static readonly Dictionary<char, string> SubscriptMap = new()
    {
        ['0'] = "₀", ['1'] = "₁", ['2'] = "₂", ['3'] = "₃", ['4'] = "₄",
        ['5'] = "₅", ['6'] = "₆", ['7'] = "₇", ['8'] = "₈", ['9'] = "₉",
        ['+'] = "₊", ['-'] = "₋", ['='] = "₌", ['('] = "₍", [')'] = "₎",
        ['a'] = "ₐ", ['e'] = "ₑ", ['i'] = "ᵢ", ['n'] = "ₙ", ['o'] = "ₒ",
        ['r'] = "ᵣ", ['u'] = "ᵤ", ['v'] = "ᵥ", ['x'] = "ₓ"
    };

    private static readonly Dictionary<string, string> Symbols = new()
    {
        // 希腊字母（小写）
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ",
        ["epsilon"] = "ε", ["varepsilon"] = "ε", ["zeta"] = "ζ", ["eta"] = "η",
        ["theta"] = "θ", ["vartheta"] = "ϑ", ["iota"] = "ι", ["kappa"] = "κ",
        ["lambda"] = "λ", ["mu"] = "μ", ["nu"] = "ν", ["xi"] = "ξ",
        ["omicron"] = "ο", ["pi"] = "π", ["varpi"] = "ϖ", ["rho"] = "ρ",
        ["varrho"] = "ϱ", ["sigma"] = "σ", ["varsigma"] = "ς", ["tau"] = "τ",
        ["upsilon"] = "υ", ["phi"] = "φ", ["varphi"] = "φ", ["chi"] = "χ",
        ["psi"] = "ψ", ["omega"] = "ω",
        // 希腊字母（大写）
        ["Gamma"] = "Γ", ["Delta"] = "Δ", ["Theta"] = "Θ", ["Lambda"] = "Λ",
        ["Xi"] = "Ξ", ["Pi"] = "Π", ["Sigma"] = "Σ", ["Upsilon"] = "Υ",
        ["Phi"] = "Φ", ["Psi"] = "Ψ", ["Omega"] = "Ω",
        // 乘号 / 比较符 / 关系符
        ["cdot"] = "·", ["times"] = "×", ["div"] = "÷", ["pm"] = "±", ["mp"] = "∓",
        ["in"] = "∈", ["notin"] = "∉", ["ni"] = "∋",
        ["subset"] = "⊂", ["supset"] = "⊃", ["subseteq"] = "⊆", ["supseteq"] = "⊇",
        ["approx"] = "≈", ["equiv"] = "≡", ["neq"] = "≠", ["ne"] = "≠",
        ["leq"] = "≤", ["le"] = "≤", ["geq"] = "≥", ["ge"] = "≥",
        ["ll"] = "≪", ["gg"] = "≫", ["sim"] = "∼", ["simeq"] = "≃",
        ["propto"] = "∝", ["to"] = "→", ["rightarrow"] = "→", ["leftarrow"] = "←",
        ["Rightarrow"] = "⇒", ["Leftarrow"] = "⇐", ["Leftrightarrow"] = "⇔",
        ["forall"] = "∀", ["exists"] = "∃", ["nexists"] = "∄",
        ["neg"] = "¬", ["lnot"] = "¬", ["land"] = "∧", ["wedge"] = "∧",
        ["lor"] = "∨", ["vee"] = "∨", ["cup"] = "∪", ["cap"] = "∩",
        // 其它常用数学符号
        ["infty"] = "∞", ["sum"] = "∑", ["prod"] = "∏", ["int"] = "∫",
        ["partial"] = "∂", ["nabla"] = "∇", ["emptyset"] = "∅", ["varnothing"] = "∅",
        ["angle"] = "∠", ["circ"] = "°", ["prime"] = "′", ["doubleprime"] = "″",
        ["bullet"] = "•", ["dots"] = "…", ["ldots"] = "…", ["cdots"] = "⋯",
        ["vdots"] = "⋮", ["therefore"] = "∴", ["because"] = "∵",
        ["quad"] = "  ", ["qquad"] = "    ", ["colon"] = " "
    };
}
