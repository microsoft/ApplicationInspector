using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RuleLanguages = Microsoft.ApplicationInspector.RulesEngine.Languages;
using Microsoft.CST.RecursiveExtractor;
using Xunit;

namespace AppInspector.Tests.RuleProcessor;

public class XPathLineEndingTests
{
    private readonly RuleLanguages _languages = new();

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void XPathRegexPreservesPaddedElementText(string newline)
    {
        var value = $" {newline} net471\t {newline}";
        var xml = $"<?xml version=\"1.0\"?>{newline}<Project>{newline}<TargetFramework>{value}</TargetFramework>{newline}</Project>";
        var processor = RuleTestHelpers.BuildRuleAndProcessor("XPATH_PADDED", @"\A\s*net471\s*\z", "regex", "//TargetFramework");

        Assert.True(_languages.FromFileNameOut("test.xml", out var info));
        var match = Assert.Single(processor.AnalyzeFile(xml, new FileEntry("test.xml", new MemoryStream()), info));

        Assert.Equal(xml.IndexOf(value, StringComparison.Ordinal), match.Boundary.Index);
        Assert.Equal(value.Length, match.Boundary.Length);
        Assert.Equal(value, xml.Substring(match.Boundary.Index, match.Boundary.Length));
    }

    [Theory]
    [InlineData("\n", "regex")]
    [InlineData("\r\n", "regex")]
    [InlineData("\n", "string")]
    [InlineData("\r\n", "string")]
    [InlineData("\n", "substring")]
    [InlineData("\r\n", "substring")]
    public void XPathMatchOffsetsUseOriginalLineEndings(string newline, string patternType)
    {
        var xml = $"<root>{newline}<item>{newline}Before{newline}Target{newline}After{newline}</item>{newline}</root>";
        AssertTargetMatch(xml, "//item", patternType, xml.IndexOf("Target", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\n", "regex")]
    [InlineData("\r\n", "regex")]
    [InlineData("\n", "string")]
    [InlineData("\r\n", "string")]
    [InlineData("\n", "substring")]
    [InlineData("\r\n", "substring")]
    public void XPathSelectsCorrectDuplicateElement(string newline, string patternType)
    {
        var value = $"{newline}Target{newline}";
        var xml = $"<root><item id='first'>{value}</item><item id='second'>{value}</item></root>";
        AssertTargetMatch(xml, "//item[@id='second']", patternType, xml.LastIndexOf("Target", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\n", "regex")]
    [InlineData("\r\n", "regex")]
    [InlineData("\n", "string")]
    [InlineData("\r\n", "string")]
    [InlineData("\n", "substring")]
    [InlineData("\r\n", "substring")]
    public void XPathReturnsDistinctDuplicateBoundaries(string newline, string patternType)
    {
        var value = $"{newline}Target{newline}";
        var xml = $"<root><item>{value}</item><item>{value}</item><item>{value}</item></root>";
        var processor = RuleTestHelpers.BuildRuleAndProcessor("XPATH_DUPLICATES", "Target", patternType, "//item");

        Assert.True(_languages.FromFileNameOut("test.xml", out var info));
        var matches = processor.AnalyzeFile(xml, new FileEntry("test.xml", new MemoryStream()), info).ToList();

        Assert.Equal(3, matches.Count);
        Assert.Equal(3, matches.Select(match => match.Boundary.Index).Distinct().Count());
        foreach (var match in matches)
        {
            Assert.Equal("Target", xml.Substring(match.Boundary.Index, match.Boundary.Length));
        }
    }

    [Theory]
    [InlineData("\n", "regex")]
    [InlineData("\r\n", "regex")]
    [InlineData("\n", "string")]
    [InlineData("\r\n", "string")]
    [InlineData("\n", "substring")]
    [InlineData("\r\n", "substring")]
    public void XPathHandlesNamespacedElementsAndQuotedTagTerminators(string newline, string patternType)
    {
        var xml = $"<root xmlns:p='urn:test'>{newline}<p:item label=\"a > b\">{newline}Target{newline}</p:item>{newline}</root>";
        var namespaces = new Dictionary<string, string> { ["p"] = "urn:test" };
        AssertTargetMatch(xml, "//p:item", patternType, xml.IndexOf("Target", StringComparison.Ordinal), namespaces);
    }

    [Theory]
    [InlineData("regex")]
    [InlineData("string")]
    [InlineData("substring")]
    public void XPathSupportsMixedLineEndings(string patternType)
    {
        const string xml = "<root>\n<item>\r\nBefore\nTarget\r\nAfter\n</item>\r\n</root>";
        AssertTargetMatch(xml, "//item", patternType, xml.IndexOf("Target", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\n", "regex")]
    [InlineData("\r\n", "regex")]
    [InlineData("\n", "string")]
    [InlineData("\r\n", "string")]
    [InlineData("\n", "substring")]
    [InlineData("\r\n", "substring")]
    public void XPathTextNodeSelectionPreservesSourceOffsets(string newline, string patternType)
    {
        var xml = $"<root>{newline}<item>{newline}Before{newline}Target{newline}</item></root>";
        AssertTargetMatch(xml, "//item/text()", patternType, xml.IndexOf("Target", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\n", "regex")]
    [InlineData("\r\n", "regex")]
    [InlineData("\n", "string")]
    [InlineData("\r\n", "string")]
    [InlineData("\n", "substring")]
    [InlineData("\r\n", "substring")]
    public void XPathCDataPreservesSourceOffsets(string newline, string patternType)
    {
        var xml = $"<root>{newline}<item><![CDATA[{newline}Before{newline}Target{newline}]]></item></root>";
        AssertTargetMatch(xml, "//item", patternType, xml.IndexOf("Target", StringComparison.Ordinal));
    }

    private void AssertTargetMatch(string xml, string xpath, string patternType, int expectedIndex,
        Dictionary<string, string>? namespaces = null)
    {
        var processor = RuleTestHelpers.BuildRuleAndProcessor("XPATH_SOURCE_OFFSET", "Target", patternType, xpath,
            namespaces ?? new Dictionary<string, string>());

        Assert.True(_languages.FromFileNameOut("test.xml", out var info));
        var match = Assert.Single(processor.AnalyzeFile(xml, new FileEntry("test.xml", new MemoryStream()), info));

        Assert.Equal(expectedIndex, match.Boundary.Index);
        Assert.Equal("Target".Length, match.Boundary.Length);
        Assert.Equal("Target", xml.Substring(match.Boundary.Index, match.Boundary.Length));
        Assert.Equal("Target", match.Sample);
    }
}
