using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace StructSpecAssistant.App;

/// <summary>
/// 把 LaTeX 子集转换为 WPF 视觉元素（受限递归下降解析，不引入网络或新 NuGet）。
/// 支持：_/^ 单字符及花括号组上下标、\frac 分式、\sqrt 根号（含可选 n 次根）、
/// 常见希腊字母/比较符/乘号、括号与普通变量。上下标与分式以真正的 WPF 视觉布局表达，
/// 不把 _0、^(...) 作为最终视觉文本。未知命令降级为可读命令名，不崩溃、不吞内容。
/// </summary>
public static class MathVisualFactory
{
    private static readonly FontFamily MathFont = new("Cambria Math");

    /// <summary>构建行内数学元素（TextBlock；上下标用 BaselineAlignment，分式/根号用布局容器）。</summary>
    public static FrameworkElement BuildInline(string latex, double fontSize = 14, Brush? foreground = null)
    {
        var color = foreground ?? Brushes.SteelBlue;
        var block = new TextBlock
        {
            FontFamily = MathFont,
            FontSize = fontSize,
            Foreground = color,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var index = 0;
        AppendExpression(block, latex, ref index, fontSize, color);
        return block;
    }

    /// <summary>构建块级数学元素（居中、可换行、字号放大）。</summary>
    public static FrameworkElement BuildBlock(string latex, double fontSize = 18, Brush? foreground = null)
    {
        var color = foreground ?? Brushes.DarkSlateBlue;
        var block = new TextBlock
        {
            FontFamily = MathFont,
            FontSize = fontSize,
            Foreground = color,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var index = 0;
        AppendExpression(block, latex, ref index, fontSize, color);
        return block;
    }

    /// <summary>递归下降主循环：顺序追加普通字符/命令/上下标，遇未配对的 '}' 结束当前层。</summary>
    private static void AppendExpression(TextBlock block, string s, ref int i, double fontSize, Brush foreground)
    {
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '}')
            {
                i++;
                return;
            }
            if (c == '\\')
            {
                AppendCommand(block, s, ref i, fontSize, foreground);
                continue;
            }
            if (c is '^' or '_')
            {
                AppendScript(block, s, ref i, c, fontSize, foreground);
                continue;
            }
            if (c == '{')
            {
                // 花括号组在表达式层是透明的：组内内容顺序追加，遇 '}' 结束该组。
                i++;
                continue;
            }
            if (c == ' ')
            {
                i++;
                continue;
            }
            block.Inlines.Add(new Run(c.ToString()));
            i++;
        }
    }

    private static void AppendScript(TextBlock block, string s, ref int i, char kind, double fontSize, Brush foreground)
    {
        i++; // 跳过 ^ 或 _
        var scriptFontSize = fontSize * 0.72;
        var script = new TextBlock
        {
            FontFamily = MathFont,
            FontSize = scriptFontSize,
            Foreground = foreground,
            TextWrapping = TextWrapping.NoWrap
        };
        if (i < s.Length && s[i] == '{')
        {
            i++;
            AppendExpression(script, s, ref i, scriptFontSize, foreground);
        }
        else if (i < s.Length && s[i] != '}')
        {
            AppendExpression(script, s, ref i, scriptFontSize, foreground);
        }
        if (script.Inlines.Count == 0) return; // 空脚本（x^{} / 孤立 ^）不产生视觉内容
        block.Inlines.Add(new InlineUIContainer(script)
        {
            BaselineAlignment = kind == '^' ? BaselineAlignment.Superscript : BaselineAlignment.Subscript
        });
    }

    private static void AppendCommand(TextBlock block, string s, ref int i, double fontSize, Brush foreground)
    {
        var nameStart = i + 1;
        var j = nameStart;
        while (j < s.Length && char.IsLetter(s[j])) j++;
        var name = s[nameStart..j];
        i = j;

        if (name.Length == 0)
        {
            // 单符号命令：\{ \} \( \) \[ \] \| \ 等。
            if (i < s.Length)
            {
                var symbol = s[i];
                i++;
                switch (symbol)
                {
                    case '{': block.Inlines.Add(new Run("{")); return;
                    case '}': block.Inlines.Add(new Run("}")); return;
                    case '(': block.Inlines.Add(new Run("(")); return;
                    case ')': block.Inlines.Add(new Run(")")); return;
                    case '[': block.Inlines.Add(new Run("[")); return;
                    case ']': block.Inlines.Add(new Run("]")); return;
                    case '|': block.Inlines.Add(new Run("|")); return;
                    case '%': block.Inlines.Add(new Run("%")); return;
                    case '#': block.Inlines.Add(new Run("#")); return;
                    case '$': block.Inlines.Add(new Run("$")); return;
                    case '&': block.Inlines.Add(new Run("&")); return;
                    case ' ': block.Inlines.Add(new Run(" ")); return;
                    case '\\': return; // LaTeX 换行符 \\ 降级为空白
                    default: block.Inlines.Add(new Run("\\" + symbol)); return; // 未知单符号保留原文
                }
            }
            return;
        }

        switch (name)
        {
            case "frac":
            case "dfrac":
            case "tfrac":
            case "cfrac":
            {
                if (TrySkipBrace(s, ref i, out var numerator) && TrySkipBrace(s, ref i, out var denominator))
                {
                    block.Inlines.Add(new InlineUIContainer(BuildFraction(numerator, denominator, fontSize, foreground))
                    {
                        BaselineAlignment = BaselineAlignment.Center
                    });
                    return;
                }
                block.Inlines.Add(new Run(name)); // 参数不全时降级为命令名
                return;
            }

            case "sqrt":
            {
                string? power = null;
                if (i < s.Length && s[i] == '[')
                {
                    var close = s.IndexOf(']', i + 1);
                    if (close > i) { power = s[(i + 1)..close]; i = close + 1; }
                }
                if (TrySkipBrace(s, ref i, out var radicand))
                {
                    block.Inlines.Add(new InlineUIContainer(BuildSqrt(radicand, power, fontSize, foreground))
                    {
                        BaselineAlignment = BaselineAlignment.Center
                    });
                    return;
                }
                block.Inlines.Add(new Run("√"));
                return;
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
                if (TrySkipBrace(s, ref i, out var content))
                {
                    block.Inlines.Add(new Run(content)); // 文本原样保留，便于可读/复制。
                    return;
                }
                return;
            }

            case "left":
            case "right":
            {
                // 跳过定界符限定词，保留紧随其后的括号（( ) [ ] { } | .）。
                if (i < s.Length)
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        var delimiter = s[i + 1];
                        i += 2;
                        if (delimiter is '{' or '}') block.Inlines.Add(new Run(delimiter == '{' ? "{" : "}"));
                        else if (delimiter is not '\\' and not '.') block.Inlines.Add(new Run(delimiter.ToString()));
                        return;
                    }
                    var d = s[i++];
                    if (d is not '.') block.Inlines.Add(new Run(d.ToString()));
                }
                return;
            }

            default:
                // 希腊字母/比较符/乘号等映射；未知命令保留命令名（不崩溃、不吞内容）。
                block.Inlines.Add(new Run(Symbols.TryGetValue(name, out var unicode) ? unicode : name));
                return;
        }
    }

    /// <summary>分式：分子在上、分母在下，中间一条横线（Grid 布局）。</summary>
    private static FrameworkElement BuildFraction(string numerator, string denominator, double fontSize, Brush foreground)
    {
        var grid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0)
        };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var numeratorBlock = new TextBlock
        {
            FontFamily = MathFont,
            FontSize = fontSize * 0.85,
            Foreground = foreground,
            TextAlignment = TextAlignment.Center,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = fontSize * 0.88,
            Padding = new Thickness(2, 0, 2, 0)
        };
        var index = 0;
        AppendExpression(numeratorBlock, numerator, ref index, fontSize * 0.85, foreground);
        Grid.SetRow(numeratorBlock, 0);
        grid.Children.Add(numeratorBlock);

        var line = new Border
        {
            Height = 1,
            Background = foreground,
            Margin = new Thickness(0, 0.5, 0, 0.5),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Grid.SetRow(line, 1);
        grid.Children.Add(line);

        var denominatorBlock = new TextBlock
        {
            FontFamily = MathFont,
            FontSize = fontSize * 0.85,
            Foreground = foreground,
            TextAlignment = TextAlignment.Center,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = fontSize * 0.88,
            Padding = new Thickness(2, 0, 2, 0)
        };
        index = 0;
        AppendExpression(denominatorBlock, denominator, ref index, fontSize * 0.85, foreground);
        Grid.SetRow(denominatorBlock, 2);
        grid.Children.Add(denominatorBlock);

        return grid;
    }

    /// <summary>根号：左侧 √（可带上标 n 次根幂），右侧被开方内容上方一条横线。</summary>
    private static FrameworkElement BuildSqrt(string radicand, string? power, double fontSize, Brush foreground)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var radical = new TextBlock
        {
            FontFamily = MathFont,
            FontSize = fontSize,
            Foreground = foreground,
            VerticalAlignment = VerticalAlignment.Center
        };
        radical.Inlines.Add(new Run("√"));
        if (power is not null)
        {
            radical.Inlines.Add(new Run(power)
            {
                FontSize = fontSize * 0.7,
                BaselineAlignment = BaselineAlignment.Superscript
            });
        }
        panel.Children.Add(radical);

        var content = new TextBlock
        {
            FontFamily = MathFont,
            FontSize = fontSize,
            Foreground = foreground,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var index = 0;
        AppendExpression(content, radicand, ref index, fontSize, foreground);
        panel.Children.Add(new Border
        {
            BorderBrush = foreground,
            BorderThickness = new Thickness(0, 1.2, 0, 0),
            Padding = new Thickness(3, 0, 0, 0),
            Child = content,
            VerticalAlignment = VerticalAlignment.Center
        });

        return panel;
    }

    /// <summary>读取平衡的花括号组内容（含嵌套），成功时 i 越过 '}'。</summary>
    private static bool TrySkipBrace(string s, ref int i, out string content)
    {
        content = string.Empty;
        var start = i;
        if (start >= s.Length || s[start] != '{') return false;
        var depth = 0;
        var k = start;
        while (k < s.Length)
        {
            if (s[k] == '{') depth++;
            else if (s[k] == '}')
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

    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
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
