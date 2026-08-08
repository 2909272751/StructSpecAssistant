using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class StandardIdentitySplitterTests
{
    [Fact]
    public void SplitsAggregateAtRecognizedStandardCovers()
    {
        var pages = new[]
        {
            new SourcePageIdentity("a.htm", "中华人民共和国国家标准\n建筑结构荷载规范\nGB 50009-2012", ""),
            new SourcePageIdentity("b.htm", "第一章 总则", ""),
            new SourcePageIdentity("c.htm", "中华人民共和国国家标准\n混凝土结构设计规范\nGB 50010-2010", ""),
            new SourcePageIdentity("d.htm", "第一章 总则", "")
        };

        var segments = StandardIdentitySplitter.Split(pages);
        Assert.Equal(2, segments.Count);
        Assert.Equal("GB50009-2012", segments[0].Key);
        Assert.Equal(0, segments[0].StartIndex);
        Assert.Equal(1, segments[0].EndIndex);
        Assert.Equal(2, segments[1].StartIndex);
    }
}
