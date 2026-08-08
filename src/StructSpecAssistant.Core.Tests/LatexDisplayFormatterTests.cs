using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class LatexDisplayFormatterTests
{
    [Fact]
    public void MuSubscriptAndFractionBecomeReadable()
    {
        var display = LatexDisplayFormatter.ToDisplay(@"\mu_N = \frac{N}{f_c \cdot A}");
        Assert.Contains("μ", display);
        Assert.Contains("_N", display);
        Assert.Contains("/", display);
        Assert.Contains("·", display);
        Assert.Contains("A", display);
    }

    [Fact]
    public void RhoGreaterThanAndNestedSubscriptAreReadable()
    {
        var display = LatexDisplayFormatter.ToDisplay(@"\rho_v = \frac{A_{sv}}{A_c} \geq \rho_{v,min}");
        Assert.Contains("ρ", display);
        Assert.Contains("≥", display);
        Assert.Contains("/", display);
    }

    [Fact]
    public void NestedFractionHandled()
    {
        Assert.Equal("((a)/(b))/(c)", LatexDisplayFormatter.ToDisplay(@"\frac{\frac{a}{b}}{c}"));
    }

    [Fact]
    public void SuperscriptConvertedToUnicode()
    {
        Assert.Equal("x²", LatexDisplayFormatter.ToDisplay(@"x^{2}"));
    }

    [Fact]
    public void GreekLettersMapped()
    {
        Assert.Equal("αβ", LatexDisplayFormatter.ToDisplay(@"\alpha\beta"));
    }

    [Fact]
    public void LeftRightDelimitersKept()
    {
        Assert.Equal("((a)/(b))", LatexDisplayFormatter.ToDisplay(@"\left(\frac{a}{b}\right)"));
    }

    [Fact]
    public void UnknownCommandPreservedNotDropped()
    {
        Assert.Equal("frobnicate", LatexDisplayFormatter.ToDisplay(@"\frobnicate"));
    }
}
