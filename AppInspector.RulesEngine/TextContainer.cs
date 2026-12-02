// Copyright (C) Microsoft. All rights reserved. Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;
using JsonCons.JsonPath;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using YamlDotNet.RepresentationModel;

namespace Microsoft.ApplicationInspector.RulesEngine;

/// <summary>
///     Class to handle text as a searchable container
/// </summary>
public class TextContainer
{
    private readonly ILogger _logger;

    private readonly string inline;
    private readonly string prefix;
    private readonly string suffix;

    // Window/offset constants used for XML/XPath boundary reconstruction.
    // These constrain local searches to avoid scanning entire large documents while
    // remaining generous enough for typical formatting (attributes spread across a tag line,
    // element content near reported line info, and a broader fallback when line info is
    // imperfect). Adjust cautiously as they directly impact performance and match accuracy.
    private const int XmlAttributeSearchWindow = 400;     // Max chars to scan forward for an attribute value on the same line
    private const int XmlElementSearchLookBehind = 100;   // Chars to look back from reported line position when locating element start
    private const int XmlElementSearchLookAhead = 500;    // Chars to look forward from reported line position for element content
    private const int XmlElementFallbackWindow = 800;     // Fallback scan window when precise line-info based match fails

    private bool _triedToConstructJsonDocument;
    private JsonDocument? _jsonDocument;
    private object _jsonLock = new();

    private bool _triedToConstructXDocument;
    private XDocument? _xDocument;
    private object _xdocumentLock = new();

    private bool _triedToConstructYmlDocument;
    private YamlStream? _ymlDocument;
    private object _yamlLock = new();
    private readonly string? _filePath;

    /// <summary>
    ///     Creates new instance
    /// </summary>
    /// <param name="content"> Text to work with </param>
    /// <param name="language"> The language of the test </param>
    /// <param name="languages">
    ///     An instance of the <see cref="Languages" /> class containing the information for language
    ///     mapping to use.
    /// </param>
    /// <param name="loggerFactory">An optional logger factory to receive error messages</param>
    /// <param name="filePath">A string which represents the location of the file the contents of this container contains used to enrich error messages to the <paramref name="loggerFactory"/></param>
    public TextContainer(string content, string language, Languages languages, ILoggerFactory? loggerFactory = null, string? filePath = null)
    {
        _filePath = filePath;
        _logger = loggerFactory?.CreateLogger<TextContainer>() ?? NullLogger<TextContainer>.Instance;
        Language = language;
        FullContent = content;
        LineEnds = new List<int> { 0 };
        LineStarts = new List<int> { 0, 0 };

        // Find line end in the text
        var pos = FullContent.IndexOf('\n');
        while (pos > -1)
        {
            LineEnds.Add(pos);

            if (pos + 1 < FullContent.Length)
            {
                LineStarts.Add(pos + 1);
            }

            pos = FullContent.IndexOf('\n', pos + 1);
        }

        if (LineEnds.Count < LineStarts.Count)
        {
            LineEnds.Add(FullContent.Length - 1);
        }

        prefix = languages.GetCommentPrefix(Language);
        suffix = languages.GetCommentSuffix(Language);
        inline = languages.GetCommentInline(Language);
        Languages = languages;
    }

    public Languages Languages { get; set; }

    /// <summary>
    ///     The full string of the TextContainer represents.
    /// </summary>
    public string FullContent { get; }

    /// <summary>
    ///     The code language of the file
    /// </summary>
    public string Language { get; }

    /// <summary>
    ///     One-indexed array of the character indexes of the ends of the lines in FullContent.
    /// </summary>
    public List<int> LineEnds { get; }

    /// <summary>
    ///     One-indexed array of the character indexes of the starts of the lines in FullContent.
    /// </summary>
    public List<int> LineStarts { get; }

    /// <summary>
    ///     A dictionary mapping character index in FullContent to if a specific character is commented.  See IsCommented to
    ///     use.
    /// </summary>
    private ConcurrentDictionary<int, bool> CommentedStates { get; } = new();

    internal IEnumerable<(string, Boundary)> GetStringFromJsonPath(string Path)
    {
        lock (_jsonLock)
        {
            if (!_triedToConstructJsonDocument)
            {
                try
                {
                    _triedToConstructJsonDocument = true;
                    _jsonDocument = JsonDocument.Parse(FullContent);
                }
                catch (Exception e)
                {
                    _logger.LogError("Failed to parse {1} as a JSON document: {0}", e.Message, _filePath);
                    _jsonDocument = null;
                }
            }
        }

        if (_jsonDocument is null)
        {
            yield break;
        }

        var selector = JsonSelector.Parse(Path);

        var values = selector.Select(_jsonDocument.RootElement);

        var field = typeof(JsonElement).GetField("_idx", BindingFlags.NonPublic | BindingFlags.Instance);
        if (field is null)
        {
            _logger.LogWarning("Failed to access _idx field of JsonElement.");
        }
        else
        {
            foreach (var ele in values)
                // Private access hack
                // The idx field is the start of the JSON element, including markup that isn't directly part of the element itself
                if (field.GetValue(ele) is int idx)
                {
                    // ele.ToString doesn't return the raw string from the json for booleans, it returns a capitalized False/True but JSON requires lower case false/true to parse
                    var eleString = ele.ValueKind is JsonValueKind.False ? "false" : ele.ValueKind is JsonValueKind.True ? "true" : ele.ToString();
                    if (eleString is { } denulledString)
                    {
                        var location = new Boundary
                        {
                            // Adjust the index to the start of the actual element
                            Index = FullContent[idx..].IndexOf(denulledString, StringComparison.Ordinal) + idx,
                            Length = eleString.Length
                        };
                        yield return (eleString, location);
                    }
                }
        }
    }

    /// <summary>
    ///     Maps a single XML text node to its original source, accounting for XML newline normalization.
    /// </summary>
    private Boundary? GetXmlTextBoundary(XObject obj, string value)
    {
        var text = obj as XText;
        if (obj is XElement element && element.FirstNode == element.LastNode)
        {
            text = element.FirstNode as XText;
        }

        if (text is null || text is not IXmlLineInfo lineInfo || !lineInfo.HasLineInfo())
        {
            return null;
        }

        var line = lineInfo.LineNumber;
        var column = lineInfo.LinePosition;
        if (line <= 0 || line >= LineStarts.Count || column <= 0)
        {
            return null;
        }

        var sourceStart = (long)LineStarts[line] + column - 1;
        if (sourceStart < 0 || sourceStart >= FullContent.Length)
        {
            return null;
        }

        var sourceEnd = (int)sourceStart;
        if (value.Length <= FullContent.Length - sourceEnd &&
            FullContent.AsSpan(sourceEnd, value.Length).SequenceEqual(value.AsSpan()))
        {
            return new Boundary { Index = sourceEnd, Length = value.Length };
        }

        foreach (var character in value)
        {
            if (sourceEnd >= FullContent.Length)
            {
                return null;
            }

            var sourceCharacter = FullContent[sourceEnd++];
            if (sourceCharacter == '\r')
            {
                if (sourceEnd < FullContent.Length && FullContent[sourceEnd] == '\n')
                {
                    sourceEnd++;
                }
                sourceCharacter = '\n';
            }

            if (sourceCharacter != character)
            {
                return null;
            }
        }

        return new Boundary { Index = (int)sourceStart, Length = sourceEnd - (int)sourceStart };
    }

    /// <summary>
    ///     Try to process an XObject using line info for precise boundary detection.
    /// </summary>
    /// <param name="obj">The XObject to process</param>
    /// <param name="value">The string value of the object</param>
    /// <param name="usedElementPositions">Set of already used element positions</param>
    /// <returns>True if the object was successfully processed and a boundary was yielded</returns>
    private IEnumerable<(string, Boundary)> TryProcessWithLineInfo(XObject obj, string value, HashSet<int> usedElementPositions)
    {
        if (GetXmlTextBoundary(obj, value) is { } textBoundary)
        {
            usedElementPositions.Add(textBoundary.Index);
            // Literal and regex matching must use the same source text so CRLF does not shift match offsets.
            yield return (GetBoundaryText(textBoundary), textBoundary);
            yield break;
        }

        if (!(obj is IXmlLineInfo li && li.HasLineInfo()))
        {
            yield break;
        }

        var line = li.LineNumber; // 1-based per IXmlLineInfo
        var col = li.LinePosition; // 1-based per IXmlLineInfo
        // Defensive: ensure line index is within our sentinel-based one-indexed arrays
        if (line <= 0 || line >= LineStarts.Count)
        {
            yield break; // Invalid line info
        }

        // Clamp column to at least 1 to avoid negative offset; XML producers should give >=1 but be robust
        if (col < 1)
        {
            col = 1;
        }

        // Compute base index; guard against overflow beyond content length
        var startOfLineIdx = LineStarts[line];
        var baseIdx = startOfLineIdx + (col - 1);
        if (baseIdx < 0)
        {
            baseIdx = 0;
        }
        else if (baseIdx >= FullContent.Length)
        {
            // If column points past end of file/line, bail early; no reliable mapping
            yield break;
        }
        int mappedIndex = baseIdx;

        if (obj is XAttribute attrObj)
        {
            // Attribute line position points to start of name. Find value within a local window.
            var window = FullContent.AsSpan(baseIdx, Math.Min(XmlAttributeSearchWindow, FullContent.Length - baseIdx));
            
            // For namespaced attributes, we need to check both the full name and just the local name
            // because the XML might use namespace prefixes differently than the XPath
            var possiblePatterns = new[] 
            {
                attrObj.Name.ToString() + "=",  // Full name (e.g., "android:debuggable=")
                attrObj.Name.LocalName + "="    // Local name only (e.g., "debuggable=")
            };

            var targetVal = value.AsSpan();
            foreach (var possible in possiblePatterns)
            {
                var rel = window.IndexOf(possible, StringComparison.Ordinal);
                if (rel >= 0)
                {
                    var afterEq = baseIdx + rel + possible.Length;
                    if (afterEq < FullContent.Length)
                    {
                        var quote = FullContent[afterEq];
                        if (quote == '"' || quote == '\'')
                        {
                            var valStart = afterEq + 1;
                            if (valStart + value.Length <= FullContent.Length && FullContent.AsSpan(valStart, value.Length).SequenceEqual(targetVal))
                            {
                                mappedIndex = valStart;
                                yield return (value, new Boundary { Index = mappedIndex, Length = value.Length });
                                yield break; // Found it, stop trying other patterns
                            }
                        }
                    }
                }
            }
        }
        else if (obj is XElement el && !el.HasElements)
        {
            // For a leaf element value, find the actual content between tags
            // Use line info to get close to the right element, then find its specific content
            var tagName = el.Name.LocalName;
            
            // Start searching from the line info position or a reasonable fallback
            var searchStart = Math.Max(0, baseIdx - XmlElementSearchLookBehind);
            var searchEnd = Math.Min(FullContent.Length, baseIdx + XmlElementSearchLookAhead);
            
            // Look for this specific element's opening tag
            var currentPos = searchStart;
            while (currentPos < searchEnd)
            {
                var tagPattern = "<" + tagName;
                var tagIdx = FullContent.IndexOf(tagPattern, currentPos, StringComparison.Ordinal);
                if (tagIdx < 0 || tagIdx >= searchEnd) break;
                
                // Find the end of the opening tag
                var tagCloseIdx = FullContent.IndexOf('>', tagIdx);
                if (tagCloseIdx >= 0 && tagCloseIdx + 1 < FullContent.Length)
                {
                    var contentStart = tagCloseIdx + 1;
                    
                    // Skip any whitespace after the opening tag
                    while (contentStart < FullContent.Length && char.IsWhiteSpace(FullContent[contentStart]))
                        contentStart++;
                    
                    // Check if the value is at this position
                    if (contentStart + value.Length <= FullContent.Length && 
                        FullContent.AsSpan(contentStart, value.Length).SequenceEqual(value.AsSpan()))
                    {
                        // Verify this is the right element by checking the closing tag follows
                        var expectedCloseTag = "</" + tagName + ">";
                        var afterContent = contentStart + value.Length;
                        
                        // Skip whitespace after content
                        while (afterContent < FullContent.Length && char.IsWhiteSpace(FullContent[afterContent]))
                            afterContent++;
                        
                        if (afterContent + expectedCloseTag.Length <= FullContent.Length &&
                            FullContent.AsSpan(afterContent, expectedCloseTag.Length).SequenceEqual(expectedCloseTag.AsSpan()))
                        {
                            // Check if this position has been used already for duplicate element handling
                            if (!usedElementPositions.Contains(contentStart))
                            {
                                usedElementPositions.Add(contentStart);
                                mappedIndex = contentStart;
                                yield return (value, new Boundary { Index = mappedIndex, Length = value.Length });
                                yield break; // Found this element, stop processing
                            }
                            // If this position was already used, continue searching for the next instance
                        }
                    }
                }
                
                // Move past this tag to look for the next one
                currentPos = tagIdx + tagPattern.Length;
            }
            
            // Fallback: search forward a limited window for exact value
            var fallbackWindow = Math.Min(XmlElementFallbackWindow, FullContent.Length - baseIdx);
            if (fallbackWindow > 0)
            {
                var span = FullContent.AsSpan(baseIdx, fallbackWindow);
                var rel = span.IndexOf(value, StringComparison.Ordinal);
                if (rel >= 0)
                {
                    mappedIndex = baseIdx + rel;
                    yield return (value, new Boundary { Index = mappedIndex, Length = value.Length });
                }
            }
        }
    }

    /// <summary>
    ///     If this file is XML, attempts to return the the string contents of the specified XPath applied to the file.
    ///     If the path does not exist, or the file is not XML returns empty enumeration.
    /// </summary>
    /// <param name="Path">XPath to query document with</param>
    /// <returns>Enumeration of string and Boundary tuples for the XPath matches. Boundary locations refer to the locations in the original document on disk.</returns>
    internal IEnumerable<(string, Boundary)> GetStringFromXPath(string Path, Dictionary<string, string> xpathNameSpaces)
    {
        // Lazy parse
        lock (_xdocumentLock)
        {
            if (!_triedToConstructXDocument)
            {
                try
                {
                    _triedToConstructXDocument = true;
                    _xDocument = XDocument.Parse(FullContent, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
                }
                catch (Exception e)
                {
                    _logger.LogError("Failed to parse {1} as a XML document: {0}", e.Message, _filePath);
                    _xDocument = null;
                }
            }
        }

        if (_xDocument is null)
        {
            yield break;
        }

        // Namespace manager
        var nt = new NameTable();
        var nsMgr = new XmlNamespaceManager(nt);
        
        // First, add namespaces from the document root element
        if (_xDocument.Root is not null)
        {
            foreach (var attr in _xDocument.Root.Attributes())
            {
                if (!attr.IsNamespaceDeclaration) continue;
                
                var prefix = attr.Name.LocalName;
                var namespaceUri = attr.Value;
                
                // Handle default namespace declaration (xmlns="...")
                if (attr.Name.Namespace == XNamespace.None && prefix == "xmlns")
                {
                    // This is a default namespace declaration
                    // Check if caller wants to map this to a specific prefix
                    var defaultMapping = xpathNameSpaces.FirstOrDefault(kvp => kvp.Value == namespaceUri);
                    if (defaultMapping.Key != null)
                    {
                        // Caller provided a mapping for this namespace URI, use their prefix
                        try { nsMgr.AddNamespace(defaultMapping.Key, namespaceUri); }
                        catch (Exception ex)
                        {
                            _logger.LogTrace(ex,
                                "Failed to add XML default namespace mapping using caller prefix '{prefix}' -> '{uri}' for file {file}",
                                defaultMapping.Key, namespaceUri, _filePath);
                        }
                    }
                    else
                    {
                        // Add as empty prefix for default namespace
                        try { nsMgr.AddNamespace(string.Empty, namespaceUri); }
                        catch (Exception ex)
                        {
                            _logger.LogTrace(ex,
                                "Failed to add XML default namespace mapping (empty prefix) -> '{uri}' for file {file}",
                                namespaceUri, _filePath);
                        }
                    }
                }
                else
                {
                    // Regular prefixed namespace declaration (xmlns:prefix="...")
                    // Only add if not already specified by caller
                    if (!xpathNameSpaces.ContainsKey(prefix))
                    {
                        try { nsMgr.AddNamespace(prefix, namespaceUri); }
                        catch (Exception ex)
                        {
                            _logger.LogTrace(ex,
                                "Failed to add XML namespace mapping '{prefix}' -> '{uri}' from document root for file {file}",
                                prefix, namespaceUri, _filePath);
                        }
                    }
                }
            }
        }
        
        // Then add caller supplied mappings (these can override document namespaces)
        foreach (var kvp in xpathNameSpaces)
        {
            try { nsMgr.AddNamespace(kvp.Key, kvp.Value); }
            catch (Exception ex)
            {
                _logger.LogTrace(ex,
                    "Failed to add caller-supplied XML namespace mapping '{prefix}' -> '{uri}' for file {file}",
                    kvp.Key, kvp.Value, _filePath);
            }
        }

        object? evalResult;
        try
        {
            evalResult = _xDocument.XPathEvaluate(Path, nsMgr);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("XPath evaluation failed for '{xpath}' on '{file}': {msg}", Path, _filePath, ex.Message);
            yield break;
        }

        IEnumerable<XObject> resultObjects = evalResult switch
        {
            IEnumerable<object?> seq => seq.OfType<XObject>(),
            XObject single => new[] { single },
            _ => Enumerable.Empty<XObject>()
        };
        // Track which element instances we've already mapped to avoid duplicate boundaries
        var usedElementPositions = new HashSet<int>();
        
        foreach (var obj in resultObjects)
        {
            string? value = obj switch
            {
                XElement e => e.Value,
                XAttribute a => a.Value,
                XText t => t.Value,
                _ => obj.ToString()
            };

            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            // Try line-info based boundary processing first
            var lineInfoResults = TryProcessWithLineInfo(obj, value, usedElementPositions).ToList();
            if (lineInfoResults.Any())
            {
                foreach (var result in lineInfoResults)
                {
                    yield return result;
                }
                continue;
            }

            // Last resort: basic global search
            var globalIdx = FullContent.IndexOf(value, StringComparison.Ordinal);
            if (globalIdx >= 0)
            {
                yield return (value, new Boundary { Index = globalIdx, Length = value.Length });
            }
        }
    }

    /// <summary>
    /// Find the location of the provided prefix string if any in the text container between the provided start of line index and the current index
    /// </summary>
    /// <param name="startOfLineIndex">Minimum Character index in FullContent to locate Prefix</param>
    /// <param name="currentIndex">Maximal Chracter index in FullContent to locate Prefix</param>
    /// <param name="prefix">Prefix string to attempt to locate</param>
    /// <param name="multiline">If multi-line comments should be detected</param>
    /// <returns>The index of the specified prefix string in the FullContent if found, otherwise -1</returns>
    private int GetPrefixLocation(int startOfLineIndex, int currentIndex, string prefix, bool multiline)
    {
        // Find the first potential index of the prefix
        var prefixLoc = FullContent.LastIndexOf(prefix, currentIndex, StringComparison.Ordinal);
        if (prefixLoc != -1)
        {
            // TODO: Possibly support quoted multiline comment markers
            if (multiline)
            {
                return prefixLoc;
            }
            if (prefixLoc < startOfLineIndex)
            {
                return -1;
            }
            // Check how many quote marks occur on the line before the prefix location
            // TODO: This doesn't account for multi-line strings
            var numDoubleQuotes = FullContent[startOfLineIndex..prefixLoc].Count(x => x == '"');
            var numSingleQuotes = FullContent[startOfLineIndex..prefixLoc].Count(x => x == '\'');

            // If the number of quotes is odd, this is in a string, so not actually a comment prefix
            // It might be like var address = "http://contoso.com";
            if (numDoubleQuotes % 2 == 1 || numSingleQuotes % 2 == 1)
            {
                // The second argument is the maximal index to return since this calls LastIndexOf, subtract 1 to exclude this instance
                if ((prefixLoc -1) >= startOfLineIndex)
                {
                    return GetPrefixLocation(startOfLineIndex, prefixLoc - 1, prefix, multiline);
                }
                return -1;
            }
        }

        return prefixLoc;
    }

    /// <summary>
    ///     Populates the CommentedStates Dictionary based on the index and the provided comment prefix and suffix
    /// </summary>
    /// <param name="index">The character index in FullContent</param>
    /// <param name="prefix">The comment prefix</param>
    /// <param name="suffix">The comment suffix</param>
    private void PopulateCommentedStatesInternal(int index, string prefix, string suffix, bool multiline)
    {
        // Get the line boundary for the prefix location
        var startOfLine = GetLineBoundary(index);
        // Get the index of the prefix
        var prefixLoc = GetPrefixLocation(startOfLine.Index, index, prefix, multiline);

        if (prefixLoc != -1)
        {
            if (!CommentedStates.ContainsKey(prefixLoc))
            {
                var suffixLoc = FullContent.IndexOf(suffix, prefixLoc, StringComparison.Ordinal);
                if (suffixLoc == -1)
                {
                    suffixLoc = FullContent.Length - 1;
                }

                for (var i = prefixLoc; i <= suffixLoc; i++) CommentedStates[i] = true;
            }
        }
    }

    /// <summary>
    ///     Populate the CommentedStates Dictionary based on the provided index.
    /// </summary>
    /// <param name="index">The character index in FullContent to work based on.</param>
    public void PopulateCommentedState(int index)
    {
        var inIndex = index;
        if (index >= FullContent.Length)
        {
            index = FullContent.Length - 1;
        }

        if (index < 0)
        {
            index = 0;
        }

        // Populate true for the indexes of the most immediately preceding instance of the multiline comment type if found
        if (!string.IsNullOrEmpty(prefix) && !string.IsNullOrEmpty(suffix))
        {
            PopulateCommentedStatesInternal(index, prefix, suffix, true);
        }

        // Populate true for indexes of the most immediately preceding instance of the single-line comment type if found
        if (!CommentedStates.ContainsKey(index) && !string.IsNullOrEmpty(inline))
        {
            PopulateCommentedStatesInternal(index, inline, "\n", false);
        }

        var i = index;
        // Everything preceding this, including this, which doesn't have a commented state is
        // therefore not commented so we backfill
        while (!CommentedStates.ContainsKey(i) && i >= 0)
        {
            CommentedStates[i--] = false;
        }

        if (inIndex != index)
        {
            CommentedStates[inIndex] = CommentedStates[index];
        }
    }

    /// <summary>
    ///     Gets the text for a given boundary
    /// </summary>
    /// <param name="boundary">The boundary to get text for.</param>
    /// <returns></returns>
    public string GetBoundaryText(Boundary boundary)
    {
        if (boundary is null)
        {
            return string.Empty;
        }

        var start = Math.Max(boundary.Index, 0);
        var end = start + boundary.Length;
        start = Math.Min(FullContent.Length, start);
        end = Math.Min(FullContent.Length, end);
        return FullContent[start..end];
    }

    /// <summary>
    ///     Returns boundary for a given index in text
    /// </summary>
    /// <param name="index"> Position in text </param>
    /// <returns> Boundary </returns>
    public Boundary GetLineBoundary(int index)
    {
        Boundary result = new();

        for (var i = 0; i < LineEnds.Count; i++)
            if (LineEnds[i] >= index)
            {
                result.Index = LineStarts[i];
                result.Length = LineEnds[i] - LineStarts[i] + 1;
                break;
            }

        return result;
    }

    /// <summary>
    ///     Return content of the line
    /// </summary>
    /// <param name="line"> Line number (one-indexed) </param>
    /// <returns> Text </returns>
    public string GetLineContent(int line)
    {
        if (line >= LineEnds.Count)
        {
            line = LineEnds.Count - 1;
        }

        var index = LineEnds[line];
        var bound = GetLineBoundary(index);
        return FullContent.Substring(bound.Index, bound.Length);
    }

    /// <summary>
    ///     Returns location (Line, Column) for given index in text
    ///     If the index is beyond the end of the file, clamps to the end
    /// </summary>
    /// <param name="index"> Position in text (line is one-indexed)</param>
    /// <returns> Location </returns>
    public Location GetLocation(int index)
    {
        for (var i = 1; i < LineEnds.Count; i++)
        {
            if (LineEnds[i] >= index)
            {
                return new Location
                {
                    Column = index - LineStarts[i],
                    Line = i
                };
            }
        }

        // If the index is beyond the end of the file, clamp to the end of the file
        if (index > LineEnds[^1])
        {
            return new Location()
            {
                Column = LineEnds[^1] - LineStarts[^1],
                Line = LineEnds.Count
            };
        }

        return new Location();
    }

    public bool IsCommented(int index)
    {
        if (!CommentedStates.ContainsKey(index))
        {
            PopulateCommentedState(index);
        }

        return CommentedStates[index];
    }

    /// <summary>
    ///     Check whether the boundary in a text matches the scope of a search pattern (code, comment etc.)
    /// </summary>
    /// <param name="scopes"> The scopes to check </param>
    /// <param name="boundary"> Boundary in the text </param>
    /// <returns> True if boundary is in a provided scope </returns>
    public bool ScopeMatch(IList<PatternScope> scopes, Boundary boundary)
    {
        if (scopes is null || !scopes.Any() || scopes.Contains(PatternScope.All))
        {
            return true;
        }

        if (Languages.IsAlwaysCommented(Language))
        {
            return scopes.Contains(PatternScope.Comment);
        }
        
        if (scopes.Contains(PatternScope.All) || string.IsNullOrEmpty(prefix))
        {
            return true;
        }

        var isInComment = IsCommented(boundary.Index);

        return (!isInComment && scopes.Contains(PatternScope.Code)) ||
               (isInComment && scopes.Contains(PatternScope.Comment));
    }

    internal IEnumerable<(string, Boundary)> GetStringFromYmlPath(string Path)
    {
        lock (_yamlLock)
        {
            if (!_triedToConstructYmlDocument)
            {
                try
                {
                    _triedToConstructYmlDocument = true;
                    _ymlDocument = new YamlStream();
                    _ymlDocument.Load(new StringReader(FullContent));
                }
                catch (Exception e)
                {
                    _logger.LogError("Failed to parse {1} as a YML document: {0}", e.Message, _filePath);
                    _ymlDocument = null;
                }
            }
        }

        if (!(_ymlDocument?.Documents.Count > 0))
        {
            yield break;
        }

        var theDocuments = _ymlDocument.Documents.ToImmutableArray();
        foreach (var match in theDocuments.Select(document => document.RootNode.Query(Path)).SelectMany(matches => matches))
        {
            // TODO: Should update Boundary object to have longs intead of int rather than this casting
            yield return (match.ToString(),
                new Boundary() { Index = (int)match.Start.Index, Length = (int)match.End.Index - (int)match.Start.Index });
        }
    }
}
