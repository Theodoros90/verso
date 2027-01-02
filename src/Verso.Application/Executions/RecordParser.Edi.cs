using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Verso.Application.Executions;

/// <summary>
/// UN/EDIFACT files (ADR 0100): one interchange (UNB … UNZ) with messages of one type, each read by the layout the author typed from the
/// partner's guideline. The envelopes' references and counts are always checked. One fault fails the whole file; messages name the segment
/// number, its tag and the field, never a value. Verso has no message dictionary. X12 isn't read yet.
/// </summary>
public static partial class RecordParser
{
    public const string Edi = "edi";
    public const string EdiFromFile = "from-file";
    public const string EdiRefuseTest = "refuse";
    public const string EdiAcceptTest = "accept";
    public const int MaxEdiSections = 20;
    public const int MaxEdiDepth = 3;
    public const int MaxEdiMessages = 10_000;
    public const int MaxEdiSegments = 100_000;
    private const int MaxUnreadTags = 50;

    public static readonly IReadOnlyDictionary<string, string> EdiTestModes = new Dictionary<string, string>
    {
        [EdiRefuseTest] = "Refuse them",
        [EdiAcceptTest] = "Accept them",
    };

    /// <summary>The character set the file states, or one of the step's code pages.</summary>
    public static IReadOnlyDictionary<string, string> EdiEncodings =>
        new[] { KeyValuePair.Create(EdiFromFile, "As the file states") }.Concat(Encodings).ToDictionary(e => e.Key, e => e.Value);

    private static readonly HashSet<string> EnvelopeTags = new(StringComparer.Ordinal) { "UNA", "UNB", "UNG", "UNH", "UNT", "UNE", "UNZ", "UNO", "UNP" };

    /// <summary>What a successful EDI step's result says about the file. Tags are segment names, never values.</summary>
    /// <param name="Unread">The segments no layout line read, by tag.</param>
    public sealed record EdiSummary(string Standard, int Messages, int Segments, IReadOnlyDictionary<string, int> Unread);

    // Layout ---------------------------------------------------------------------------------------------------------

    private enum EdiKind
    {
        Text,
        Number,
        Date,
        DateByCode,
    }

    private sealed record EdiCondition(int Element, int Component, string Value);

    private sealed record EdiField(string Name, bool IsList, string Tag, IReadOnlyList<EdiCondition> Conditions, int Element, int Component, EdiKind Kind, int Decimals, string? DatePattern, bool Required, int Line);

    private sealed class EdiSection
    {
        public string Path { get; init; } = "";
        public string Name { get; init; } = "";
        public string Tag { get; init; } = "";
        public IReadOnlyList<EdiCondition> Conditions { get; init; } = [];
        public bool IsList { get; init; }
        public bool Required { get; init; }
        public IReadOnlyList<string> Until { get; init; } = [];
        public int Line { get; init; }
        public List<EdiField> Fields { get; } = [];
        public List<EdiSection> Children { get; } = [];

        /// <summary>The tags that end this section: its own "until", the tags that start a section beside it, and what ends the section around it.</summary>
        public HashSet<string> Ends { get; } = new(StringComparer.Ordinal);

        /// <summary>The tags that end a group the layout doesn't name among this section's children, by the tag it starts with.</summary>
        public Dictionary<string, HashSet<string>> SkippedEnds { get; } = new(StringComparer.Ordinal);
    }

    private sealed record EdiLayout(EdiSection Root, string Message, IReadOnlyList<string> Versions);

    /// <summary>Design-time check of an EDI Parse step: the message type, versions, layout and list field. Empty when fine.</summary>
    public static IReadOnlyList<LayoutProblem> CheckEdiLayout(JsonElement config)
    {
        var (_, problem) = ReadEdiLayout(config);
        return problem is null ? [] : [problem];
    }

    private static (EdiLayout? Layout, LayoutProblem? Problem) ReadEdiLayout(JsonElement config)
    {
        static (EdiLayout?, LayoutProblem?) Problem(string field, string message) => (null, new LayoutProblem(field, message));

        var message = RawSetting(config, "ediMessage");
        if (!EdiMessageType().IsMatch(message))
        {
            return Problem("ediMessage", message.Length == 0
                ? "Type the message this step reads, such as INVOIC."
                : "The message must be an EDIFACT message type: six capital letters, such as INVOIC. X12 messages can't be read yet.");
        }

        var versions = RawSetting(config, "ediVersions").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (versions.Any(v => !EdiVersion().IsMatch(v)))
        {
            return Problem("ediVersions", "Write versions as in the message header, separated by commas, such as D:96A, D:01B.");
        }

        if (Setting(config, "records", OneRecord) == AllRecords && Setting(config, "listField", DefaultListField) == "interchange")
        {
            return Problem("listField", "'interchange' is used for the sender, receiver and reference of the file; choose another name.");
        }

        var text = config.TryGetProperty("ediLayout", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : "";
        if (text.Length > MaxLayoutLength)
        {
            return Problem("ediLayout", $"The layout is longer than {MaxLayoutLength:N0} characters.");
        }

        var root = new EdiSection();
        var sections = new List<EdiSection>();
        var current = root;
        var lines = LineBreak().Split(text);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string? wrong;
            if (line[0] == '[')
            {
                (var section, wrong) = ReadEdiHeading(line, i + 1, root);
                if (section is not null)
                {
                    sections.Add(section);
                    current = section;
                    wrong = sections.Count > MaxEdiSections ? $"a layout has at most {MaxEdiSections} sections." : null;
                }
            }
            else
            {
                (var field, wrong) = ReadEdiField(line, i + 1);
                if (field is not null)
                {
                    wrong = NameProblem(current, field.Name)
                        ?? (current.Fields.Count >= MaxFieldsPerSection ? $"a section has at most {MaxFieldsPerSection} fields." : null);
                    current.Fields.Add(field);
                }
            }

            if (wrong is not null)
            {
                return Problem("ediLayout", $"Layout line {i + 1}: {wrong}");
            }
        }

        if (root.Fields.Count == 0 && sections.Count == 0)
        {
            return Problem("ediLayout", "Type the layout: one field per line, such as number = BGM 2 | text required.");
        }

        SetEnds(root);
        foreach (var section in sections.Prepend(root))
        {
            if (section != root && section.Fields.Count == 0 && section.Children.Count == 0)
            {
                return Problem("ediLayout", $"Layout line {section.Line}: section '{section.Path}' has no fields.");
            }

            foreach (var field in section.Fields)
            {
                // Such a field would always be empty: say so now rather than in a run.
                var child = section.Children.Find(c => c.Tag == field.Tag);
                if (child is not null)
                {
                    return Problem("ediLayout", $"Layout line {field.Line}: {field.Tag} starts the section '{child.Path}', so '{field.Name}' can't be read here. Put it in that section.");
                }

                if (section != root && field.Tag != section.Tag && section.Ends.Contains(field.Tag))
                {
                    return Problem("ediLayout", $"Layout line {field.Line}: {field.Tag} ends the section '{section.Path}', so '{field.Name}' can't be read in it.");
                }
            }
        }

        return (new EdiLayout(root, message, versions), null);
    }

    /// <summary>Works out, for every section, which tags end it.</summary>
    private static void SetEnds(EdiSection parent)
    {
        foreach (var child in parent.Children)
        {
            child.Ends.UnionWith(child.Until);
            child.Ends.UnionWith(parent.Children.Select(c => c.Tag));
            child.Ends.UnionWith(parent.Ends);
            if (!parent.SkippedEnds.TryGetValue(child.Tag, out var skipped))
            {
                parent.SkippedEnds[child.Tag] = skipped = new HashSet<string>(StringComparer.Ordinal);
            }

            skipped.UnionWith(child.Ends);
        }

        foreach (var child in parent.Children)
        {
            SetEnds(child);
        }
    }

    private static string? NameProblem(EdiSection section, string name) =>
        section.Path.Length == 0 && name is ("interchange" or "message") ? $"'{name}' is a name Verso fills in itself; choose another."
        : section.Fields.Any(f => f.Name == name) || section.Children.Any(c => c.Name == name) ? $"'{name}' is used more than once here."
        : null;

    private static (EdiSection? Section, string? Problem) ReadEdiHeading(string line, int lineNumber, EdiSection root)
    {
        var match = EdiHeading().Match(line);
        if (!match.Success)
        {
            return (null, "write a section as [LIN = lines[]] or [NAD(1=BY) = buyer], optionally with required and then until and tags before the closing bracket.");
        }

        var tag = match.Groups["tag"].Value;
        if (EnvelopeTags.Contains(tag))
        {
            return (null, $"{tag} belongs to the envelope, which Verso reads itself.");
        }

        var (conditions, problem) = ReadEdiConditions(match.Groups["conditions"]);
        if (problem is not null)
        {
            return (null, problem);
        }

        var until = match.Groups["until"].Value.Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (until.Contains(tag))
        {
            return (null, $"every {tag} starts this section again, so it needn't be listed after until.");
        }

        var path = match.Groups["path"].Value;
        var names = path.Split('.');
        if (names.Length > MaxEdiDepth)
        {
            return (null, $"sections go at most {MaxEdiDepth} levels deep.");
        }

        var parent = root;
        foreach (var name in names[..^1])
        {
            parent = parent.Children.Find(c => c.Name == name);
            if (parent is null)
            {
                return (null, $"the section around '{path}' must be written before it.");
            }
        }

        if (NameProblem(parent, names[^1]) is { } taken)
        {
            return (null, taken);
        }

        // The first section whose conditions match takes the segment, so one after an unconditional one with the same tag never would.
        if (parent.Children.Any(c => c.Tag == tag && (c.Conditions.Count == 0 || c.Conditions.ToHashSet().SetEquals(conditions!))))
        {
            return (null, $"an earlier section already takes every such {tag}. Put sections with a condition first.");
        }

        var section = new EdiSection
        {
            Path = path,
            Name = names[^1],
            Tag = tag,
            Conditions = conditions!,
            IsList = match.Groups["list"].Success,
            Required = match.Groups["required"].Success,
            Until = until,
            Line = lineNumber,
        };
        parent.Children.Add(section);
        return (section, null);
    }

    private static (EdiField? Field, string? Problem) ReadEdiField(string line, int lineNumber)
    {
        var match = EdiFieldLine().Match(line);
        if (!match.Success)
        {
            return (null, "write a field as name = TAG element.component | type, such as total = MOA(1.1=77) 1.2 | number.");
        }

        var tag = match.Groups["tag"].Value;
        if (EnvelopeTags.Contains(tag))
        {
            return (null, $"{tag} belongs to the envelope, which Verso reads itself.");
        }

        var (conditions, problem) = ReadEdiConditions(match.Groups["conditions"]);
        if (problem is not null)
        {
            return (null, problem);
        }

        var words = match.Groups["type"].Value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (match.Groups["type"].Success && words.Count == 0)
        {
            return (null, "a type must follow the '|'.");
        }

        var required = words.Count > 0 && words[^1] == "required";
        if (required)
        {
            words.RemoveAt(words.Count - 1);
        }

        var kind = EdiKind.Text;
        var decimals = 0;
        string? pattern = null;
        switch (words)
        {
            case [] or ["text"]:
                break;
            case ["number"]:
                kind = EdiKind.Number;
                break;
            case ["number", [>= '1' and <= '9'] digit]:
                kind = EdiKind.Number;
                decimals = digit[0] - '0';
                break;
            case ["date", "by-code"]:
                kind = EdiKind.DateByCode;
                break;
            case ["date", var p] when DatePatterns.Contains(p):
                kind = EdiKind.Date;
                pattern = p;
                break;
            case ["date", ..]:
                return (null, $"a date needs by-code or one of these patterns: {string.Join(", ", DatePatterns)}.");
            default:
                return (null, "the type must be text, number, number 1 to 9 (implied decimals), or date with by-code or a pattern, optionally followed by required.");
        }

        var element = int.Parse(match.Groups["element"].Value, CultureInfo.InvariantCulture);
        var component = match.Groups["component"].Success ? int.Parse(match.Groups["component"].Value, CultureInfo.InvariantCulture) : 1;
        return (new EdiField(match.Groups["name"].Value, match.Groups["list"].Success, tag, conditions!, element, component, kind, decimals, pattern, required, lineNumber), null);
    }

    private static (IReadOnlyList<EdiCondition>? Conditions, string? Problem) ReadEdiConditions(Group group)
    {
        var conditions = new List<EdiCondition>();
        if (!group.Success)
        {
            return (conditions, null);
        }

        foreach (var part in group.Value.Split(','))
        {
            var match = EdiConditionPart().Match(part.Trim());
            if (!match.Success)
            {
                return (null, "write a condition as element.component=value, such as (1.1=137) or (1=BY), several separated by commas.");
            }

            conditions.Add(new EdiCondition(
                int.Parse(match.Groups["element"].Value, CultureInfo.InvariantCulture),
                match.Groups["component"].Success ? int.Parse(match.Groups["component"].Value, CultureInfo.InvariantCulture) : 1,
                match.Groups["value"].Value.Trim()));
        }

        return (conditions, null);
    }

    // Character set --------------------------------------------------------------------------------------------------

    /// <summary>The file's text in the character set it states (or the author chose). Content without an input's marker is text already, or base64 for a chosen code page.</summary>
    private static string DecodeEdi(string value, string? sentAs, string choice)
    {
        byte[] bytes;
        if (sentAs == Ingestion.FlatTextFile.Utf8)
        {
            bytes = Encoding.UTF8.GetBytes(value); // the file's exact bytes
        }
        else if (sentAs is null && choice is (EdiFromFile or "utf-8"))
        {
            return value;
        }
        else
        {
            try
            {
                bytes = Convert.FromBase64String(value);
            }
            catch (FormatException)
            {
                throw new ParseException("parse.encoding", "The content isn't valid base64, which is how a file in a code page is sent.");
            }
        }

        var encoding = choice;
        if (choice == EdiFromFile)
        {
            // The envelope's first characters are ASCII in every character set EDIFACT names, so Latin-1 finds the identifier.
            var head = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 400));
            var start = SkipBlank(head, 0);
            start = head.AsSpan(start).StartsWith("\u00EF\u00BB\u00BF", StringComparison.Ordinal) ? start + 3 : start;
            if (!head.AsSpan(start).StartsWith("UNA", StringComparison.Ordinal) && !head.AsSpan(start).StartsWith("UNB", StringComparison.Ordinal))
            {
                throw NotEdifact(head.AsSpan(start));
            }

            encoding = EdiCharacterSet().Match(head) is { Success: true } stated
                ? stated.Groups["set"].Value switch
                {
                    "UNOA" or "UNOB" => "ascii",
                    "UNOC" => "iso-8859-1",
                    "UNOF" => "iso-8859-7",
                    "UNOY" => "utf-8",
                    _ => throw new ParseException("parse.encoding", "The file states a character set Verso doesn't read by itself. Choose its encoding in the step."),
                }
                : throw new ParseException("parse.encoding", "The file's header doesn't state its character set. Choose its encoding in the step.");
        }

        try
        {
            var text = encoding switch
            {
                "ascii" => Strict(Encoding.ASCII),
                "utf-8" => Strict(Encoding.UTF8),
                "iso-8859-1" => Strict(Encoding.Latin1),
                _ => CodePagesEncodingProvider.Instance.GetEncoding(CodePages[encoding], EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!,
            };
            var decoded = text.GetString(bytes);
            if (choice == EdiFromFile && decoded.Any(ch => ch is >= '\u0080' and <= '\u009F' or >= '\uE000' and <= '\uF8FF'))
            {
                throw Mismatch(); // bytes these ISO sets have no letter for: the file is in another one, such as Windows-1253
            }

            return decoded;
        }
        catch (DecoderFallbackException)
        {
            throw Mismatch();
        }

        static Encoding Strict(Encoding encoding) => Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

        ParseException Mismatch() => new("parse.encoding", choice == EdiFromFile
            ? "The file holds characters outside the character set it states. Choose its real encoding in the step."
            : "The file holds characters outside the chosen encoding.");
    }

    private static ParseException NotEdifact(ReadOnlySpan<char> start) =>
        start.StartsWith("ISA", StringComparison.Ordinal)
            ? new ParseException("parse.edi_unsupported", "This looks like an X12 file, which Verso can't read yet.")
            : start.StartsWith("UIB", StringComparison.Ordinal)
                ? new ParseException("parse.edi_unsupported", "Interactive EDIFACT (UIB) can't be read.")
                : new ParseException("parse.edi_not_edi", "The content doesn't start like an EDIFACT file (UNA or UNB).");

    private static int SkipBlank(string text, int at)
    {
        while (at < text.Length && text[at] is (' ' or '\t' or '\r' or '\n' or '\u001A' or '\uFEFF' or '\u0085'))
        {
            at++;
        }

        return at;
    }

    // Segments -------------------------------------------------------------------------------------------------------

    /// <summary>A segment: its place in the file (from 1, UNA not counted) and its elements, each with its repetitions, each with its components.</summary>
    private sealed record EdiSegment(int Number, string Tag, List<List<List<string>>> Elements)
    {
        public string Value(int element, int component = 1) =>
            element <= Elements.Count && Elements[element - 1] is [var first, ..] && component <= first.Count ? first[component - 1].Trim() : "";
    }

    private sealed class EdiReader
    {
        private readonly string _text;
        private readonly char _component = ':';
        private readonly char _element = '+';
        private readonly char? _release = '?';
        private readonly char _terminator = '\'';
        private readonly char? _declaredRepetition = '*';
        private char? _repetition;
        private int _at;
        private int _number;

        public EdiReader(string text)
        {
            _text = text;
            _at = SkipBlank(text, 0);
            if (Rest.StartsWith("UNA", StringComparison.Ordinal))
            {
                if (Rest.Length < 9)
                {
                    throw new ParseException("parse.edi_separators", "The UNA header is cut off.");
                }

                var una = Rest[3..9];
                (_component, _element, _terminator) = (una[0], una[1], una[5]);
                _release = una[3] == ' ' ? null : una[3];
                _declaredRepetition = una[4] == ' ' ? null : una[4];
                char[] used = [_component, _element, _terminator, .. _release is { } r ? [r] : Array.Empty<char>()];
                if (used.Distinct().Count() != used.Length || used.Any(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c)))
                {
                    throw new ParseException("parse.edi_separators", "The separators in the UNA header can't be used: each must be a different character, not a letter, digit or space.");
                }

                _at = SkipBlank(text, _at + 9);
            }

            if (!Rest.StartsWith("UNB", StringComparison.Ordinal))
            {
                throw NotEdifact(Rest);
            }

            if (Rest.Length < 4 || Rest[3] != _element)
            {
                throw new ParseException("parse.edi_separators", "The UNB header uses other separators than expected. A file with its own separators must start with UNA.");
            }
        }

        public ReadOnlySpan<char> Rest => _text.AsSpan(_at);

        /// <summary>Only syntax version 4 has a repetition separator; in older files that character is ordinary text.</summary>
        public void UseSyntax(string version)
        {
            if (!version.StartsWith('4') || _declaredRepetition is not { } separator)
            {
                return;
            }

            if (char.IsLetterOrDigit(separator) || separator == _component || separator == _element || separator == _terminator || separator == _release)
            {
                throw new ParseException("parse.edi_separators", "The repetition separator in the UNA header can't be used: it must be a different character, not a letter or digit.");
            }

            _repetition = separator;
        }

        /// <summary>The next segment, or null at the end of the text.</summary>
        public EdiSegment? Next()
        {
            _at = SkipBlank(_text, _at);
            if (_at >= _text.Length)
            {
                return null;
            }

            if (++_number > MaxEdiSegments)
            {
                throw new ParseException("parse.too_large", $"The file has more than {MaxEdiSegments:N0} segments.");
            }

            var value = new StringBuilder();
            var components = new List<string>();
            var repetitions = new List<List<string>>();
            var elements = new List<List<List<string>>>();

            void EndComponent()
            {
                components.Add(value.ToString());
                value.Clear();
            }

            void EndRepetition()
            {
                EndComponent();
                repetitions.Add(components);
                components = [];
            }

            void EndElement()
            {
                EndRepetition();
                elements.Add(repetitions);
                repetitions = [];
            }

            while (_at < _text.Length)
            {
                var ch = _text[_at++];
                if (ch == _release)
                {
                    if (_at >= _text.Length)
                    {
                        break;
                    }

                    value.Append(_text[_at++]);
                }
                else if (ch == _terminator)
                {
                    EndElement();
                    var tag = elements[0][0][0];
                    elements.RemoveAt(0);
                    return EdiTag().IsMatch(tag)
                        ? new EdiSegment(_number, tag, elements)
                        : throw new ParseException("parse.edi_invalid", $"Segment {_number} doesn't start with a segment name of three capital letters or digits.");
                }
                else if (ch == _element)
                {
                    EndElement();
                }
                else if (ch == _component)
                {
                    EndComponent();
                }
                else if (ch == _repetition)
                {
                    EndRepetition();
                }
                else if (ch is '\r' or '\n')
                {
                    if (SkipBlank(_text, _at) >= _text.Length)
                    {
                        break; // only line breaks follow: the last segment was never ended
                    }

                    throw new ParseException("parse.edi_invalid", $"Segment {_number} has a line break inside it. Line breaks may only follow a segment.");
                }
                else
                {
                    value.Append(ch);
                }
            }

            throw new ParseException("parse.edi_envelope", $"The file ends inside segment {_number}; it may be cut off.");
        }
    }

    // Envelopes ------------------------------------------------------------------------------------------------------

    private sealed record EdiMessage(EdiSegment Header, List<EdiSegment> Segments);

    private static ParseException Envelope(EdiSegment segment, string what) => new("parse.edi_envelope", $"Segment {segment.Number} ({segment.Tag}): {what}.");

    /// <summary>Reads the whole interchange and checks that every header has its trailer with the same reference and the right count.</summary>
    private static (EdiSegment Interchange, List<EdiMessage> Messages, int Segments) ReadInterchange(string text)
    {
        var reader = new EdiReader(text);
        var interchange = reader.Next()!;
        reader.UseSyntax(interchange.Value(1, 2));
        if (interchange.Value(5).Length == 0)
        {
            throw Envelope(interchange, "the interchange has no reference");
        }

        var messages = new List<EdiMessage>();
        EdiSegment? group = null;
        EdiMessage? message = null;
        var groups = 0;
        var inGroup = 0;
        var last = interchange;
        while (reader.Next() is { } segment)
        {
            last = segment;
            if (segment.Tag is "UNO" or "UNP")
            {
                throw new ParseException("parse.edi_unsupported", $"Segment {segment.Number} ({segment.Tag}): attached objects can't be read.");
            }

            if (message is not null)
            {
                if (segment.Tag == "UNT")
                {
                    CheckTrailer(segment, message.Segments.Count + 2, "segment", message.Header.Value(1));
                    messages.Add(message);
                    inGroup++;
                    message = null;
                }
                else if (EnvelopeTags.Contains(segment.Tag))
                {
                    throw Envelope(segment, "the message before it has no UNT");
                }
                else
                {
                    message.Segments.Add(segment);
                }

                continue;
            }

            switch (segment.Tag)
            {
                case "UNH":
                    if (groups > 0 && group is null)
                    {
                        throw Envelope(segment, "a message stands outside the file's groups");
                    }

                    if (messages.Count >= MaxEdiMessages)
                    {
                        throw new ParseException("parse.too_large", $"The file has more than {MaxEdiMessages:N0} messages.");
                    }

                    if (segment.Value(1).Length == 0 || segment.Value(2).Length == 0)
                    {
                        throw Envelope(segment, "the message has no reference or type");
                    }

                    message = new EdiMessage(segment, []);
                    break;

                case "UNG" when group is null:
                    if (groups == 0 && messages.Count > 0)
                    {
                        throw Envelope(segment, "the file has messages outside its groups");
                    }

                    group = segment;
                    groups++;
                    inGroup = 0;
                    break;

                case "UNE" when group is not null:
                    CheckTrailer(segment, inGroup, "message", group.Value(5));
                    group = null;
                    break;

                case "UNZ" when group is null:
                    CheckTrailer(segment, groups > 0 ? groups : messages.Count, groups > 0 ? "group" : "message", interchange.Value(5));
                    if (messages.Count == 0)
                    {
                        throw Envelope(segment, "the file holds no message");
                    }

                    var rest = reader.Rest[SkipBlank(reader.Rest.ToString(), 0)..];
                    return rest.Length == 0
                        ? (interchange, messages, segment.Number)
                        : rest.StartsWith("UNA", StringComparison.Ordinal) || rest.StartsWith("UNB", StringComparison.Ordinal)
                            ? throw new ParseException("parse.edi_several_interchanges", "The file holds more than one interchange; send one per file.")
                            : throw Envelope(segment, "there is more content after the end of the interchange");

                case ['U', 'S', _]:
                    throw new ParseException("parse.edi_unsupported", $"Segment {segment.Number} ({segment.Tag}): EDIFACT security segments can't be read.");

                default:
                    throw Envelope(segment, "it isn't expected here");
            }
        }

        throw Envelope(last, message is not null ? "the file ends before the message's UNT" : group is not null ? "the file ends before the group's UNE" : "the file ends before the UNZ");
    }

    private static void CheckTrailer(EdiSegment trailer, int count, string what, string reference)
    {
        if (!int.TryParse(trailer.Value(1), NumberStyles.None, CultureInfo.InvariantCulture, out var stated) || stated != count)
        {
            throw Envelope(trailer, $"the {what} count doesn't match");
        }

        if (trailer.Value(2) != reference)
        {
            throw Envelope(trailer, "the reference doesn't match the one in its header");
        }
    }

    // Reading --------------------------------------------------------------------------------------------------------

    private static ParseResult ParseEdi(JsonElement config, string content, string? sentAs)
    {
        var (layout, problem) = ReadEdiLayout(config);
        if (layout is null)
        {
            return Fail("parse.layout", problem!.Message);
        }

        try
        {
            var (header, messages, segments) = ReadInterchange(DecodeEdi(content, sentAs, Setting(config, "ediEncoding", EdiFromFile)));
            var interchange = Interchange(header);
            if (interchange["test"]!.GetValue<bool>() && Setting(config, "ediTest", EdiRefuseTest) != EdiAcceptTest)
            {
                throw new ParseException("parse.edi_test", "The sender marked this file as a test, and the step refuses test files.");
            }

            var all = Setting(config, "records", OneRecord) == AllRecords;
            foreach (var message in messages)
            {
                var at = $"Segment {message.Header.Number} (UNH)";
                if (message.Header.Value(2) != layout.Message)
                {
                    throw new ParseException("parse.edi_message", $"{at}: the message isn't of the type {layout.Message} this step reads.");
                }

                if (layout.Versions.Count > 0 && !layout.Versions.Contains(Version(message.Header)))
                {
                    throw new ParseException("parse.edi_message", $"{at}: the message isn't in a version this step accepts.");
                }
            }

            if (!all && messages.Count != 1)
            {
                throw new ParseException("parse.not_single", $"The file holds {messages.Count:N0} messages; a run handles one. Choose 'Every record, as a list' to handle them all.");
            }

            var unread = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var records = new JsonArray();
            foreach (var message in messages)
            {
                var record = new JsonObject
                {
                    ["message"] = new JsonObject
                    {
                        ["type"] = message.Header.Value(2),
                        ["version"] = Version(message.Header),
                        ["reference"] = message.Header.Value(1),
                    },
                };
                ReadEdiMessage(message, layout.Root, record, unread);
                records.Add(record);
            }

            var data = new JsonObject { ["interchange"] = interchange };
            if (all)
            {
                data[Setting(config, "listField", DefaultListField)] = records;
            }
            else
            {
                foreach (var (name, value) in records[0]!.AsObject())
                {
                    data[name] = value?.DeepClone();
                }
            }

            var element = JsonSerializer.SerializeToElement(data);
            if (element.GetRawText().Length > ExecutionService.MaxDataChars)
            {
                throw new ParseException("parse.too_large", $"The data read from the file is longer than {ExecutionService.MaxDataChars:N0} characters, the most a run's data may hold.");
            }

            var named = unread.Take(MaxUnreadTags).ToDictionary(u => u.Key, u => u.Value);
            return new ParseResult(element, Edi, null, all ? records.Count : null, Edi: new EdiSummary("edifact", messages.Count, segments, named));
        }
        catch (ParseException ex)
        {
            return Fail(ex.Code, ex.Message);
        }
    }

    private static string Version(EdiSegment header) => $"{header.Value(2, 2)}:{header.Value(2, 3)}";

    private static JsonObject Interchange(EdiSegment unb)
    {
        static bool Marked(string indicator) => indicator.Length > 0 && indicator != "0";

        var (sender, receiver, reference) = (unb.Value(2), unb.Value(3), unb.Value(5));
        string? createdAt = null;
        var (date, time) = (unb.Value(4), unb.Value(4, 2));
        if (date.Length + time.Length > 0)
        {
            var pattern = (date.Length == 8 ? "yyyyMMdd" : "yyMMdd") + (time.Length == 0 ? "" : time.Length == 6 ? "HHmmss" : "HHmm");
            if (!DateTime.TryParseExact(date + time, pattern, DateCulture, DateTimeStyles.None, out var created))
            {
                throw new ParseException("parse.edi_value", $"Segment {unb.Number} (UNB): the date and time of the file can't be read.");
            }

            createdAt = created.ToString(time.Length == 0 ? "yyyy-MM-dd" : "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
        }

        return new JsonObject
        {
            ["standard"] = "edifact",
            ["sender"] = sender,
            ["senderQualifier"] = unb.Value(2, 2),
            ["receiver"] = receiver,
            ["receiverQualifier"] = unb.Value(3, 2),
            ["createdAt"] = createdAt,
            ["reference"] = reference,
            ["test"] = Marked(unb.Value(11)),
            ["ackRequested"] = Marked(unb.Value(9)),
            ["key"] = $"edifact|{sender}|{receiver}|{reference}", // one value for a Deduplicate step
        };
    }

    /// <summary>A group of segments while a message is read: a section of the layout, or one the layout doesn't name (Section null), whose segments are skipped.</summary>
    private sealed class EdiFrame(EdiSection? section, HashSet<string> ends)
    {
        public EdiSection? Section { get; } = section;
        public HashSet<string> Ends { get; } = ends;
        public List<EdiSegment> Segments { get; } = [];
        public List<EdiFrame> Children { get; } = [];
    }

    private static void ReadEdiMessage(EdiMessage message, EdiSection layout, JsonObject target, SortedDictionary<string, int> unread)
    {
        var root = new EdiFrame(layout, []);
        var open = new Stack<EdiFrame>([root]);
        foreach (var segment in message.Segments)
        {
            while (true)
            {
                var frame = open.Peek();
                if (frame.Section?.SkippedEnds.TryGetValue(segment.Tag, out var skippedEnds) == true)
                {
                    // The segment starts a group here: the first section whose conditions it meets, or one the layout doesn't name.
                    var section = frame.Section.Children.Find(c => c.Tag == segment.Tag && Meets(segment, c.Conditions));
                    var started = new EdiFrame(section, section?.Ends ?? skippedEnds);
                    started.Segments.Add(segment);
                    frame.Children.Add(started);
                    open.Push(started);
                    break;
                }

                if (frame != root && frame.Ends.Contains(segment.Tag))
                {
                    open.Pop();
                    continue;
                }

                frame.Segments.Add(segment);
                break;
            }
        }

        var read = new HashSet<int>();
        Fill(root, message.Header, target, read);
        foreach (var segment in message.Segments.Where(s => !read.Contains(s.Number)))
        {
            unread[segment.Tag] = unread.GetValueOrDefault(segment.Tag) + 1;
        }
    }

    private static bool Meets(EdiSegment segment, IReadOnlyList<EdiCondition> conditions) =>
        conditions.All(c => c.Element <= segment.Elements.Count
            && segment.Elements[c.Element - 1].Any(r => c.Component <= r.Count && r[c.Component - 1].Trim() == c.Value));

    /// <summary>Writes a section's fields and the groups inside it. <paramref name="start"/> is the segment it starts with, to say where something is missing.</summary>
    private static void Fill(EdiFrame frame, EdiSegment start, JsonObject target, HashSet<int> read)
    {
        foreach (var field in frame.Section!.Fields)
        {
            target[field.Name] = ReadField(frame, field, start, read);
        }

        foreach (var section in frame.Section.Children)
        {
            var found = frame.Children.Where(c => c.Section == section).ToList();
            if (found.Count == 0 && section.Required)
            {
                throw new ParseException("parse.edi_count", $"The group '{section.Path}' ({section.Tag}) is missing after segment {start.Number} ({start.Tag}).");
            }

            if (found.Count > 1 && !section.IsList)
            {
                var second = found[1].Segments[0];
                throw new ParseException("parse.edi_count", $"Segment {second.Number} ({second.Tag}): the group '{section.Path}' may occur once. Write it as a list, with [], to read several.");
            }

            var items = new JsonArray();
            foreach (var child in found)
            {
                read.Add(child.Segments[0].Number);
                var item = new JsonObject();
                Fill(child, child.Segments[0], item, read);
                items.Add(item);
            }

            target[section.Name] = section.IsList ? items : items.Count == 1 ? items[0]!.DeepClone() : null;
        }
    }

    private static JsonNode? ReadField(EdiFrame frame, EdiField field, EdiSegment start, HashSet<int> read)
    {
        var segments = frame.Segments.Where(s => s.Tag == field.Tag && Meets(s, field.Conditions)).ToList();
        foreach (var segment in segments)
        {
            read.Add(segment.Number);
        }

        if (!field.IsList && segments.Count > 1)
        {
            throw new ParseException("parse.edi_ambiguous",
                $"Segment {segments[1].Number} ({field.Tag}): more than one segment matches the field '{field.Name}'. Add a condition, or write {field.Name}[] to read them all.");
        }

        var values = new JsonArray();
        foreach (var segment in segments)
        {
            var repetitions = field.Element <= segment.Elements.Count ? segment.Elements[field.Element - 1] : [];
            if (!field.IsList && repetitions.Count > 1)
            {
                throw new ParseException("parse.edi_ambiguous",
                    $"Segment {segment.Number} ({field.Tag}): element {field.Element} repeats. Write {field.Name}[] to read every value of the field '{field.Name}'.");
            }

            foreach (var components in repetitions)
            {
                var raw = Component(components, field.Component);
                if (raw.Length > 0 && ReadEdiValue(raw, components, field, segment) is { } value)
                {
                    values.Add(value);
                }
            }
        }

        if (values.Count == 0 && field.Required)
        {
            throw new ParseException("parse.edi_required", $"The field '{field.Name}' ({field.Tag}) has no value in the part that starts at segment {start.Number} ({start.Tag}).");
        }

        return field.IsList ? values : values.Count == 1 ? values[0]!.DeepClone() : null;
    }

    private static string Component(List<string> components, int number) => number <= components.Count ? components[number - 1].Trim() : "";

    private static JsonValue? ReadEdiValue(string raw, List<string> components, EdiField field, EdiSegment segment)
    {
        ParseException Bad(string what) => new("parse.edi_value", $"Segment {segment.Number} ({segment.Tag}), field '{field.Name}' {what}.");

        switch (field.Kind)
        {
            case EdiKind.Number:
                if (!EdiNumber().IsMatch(raw) || (field.Decimals > 0 && raw.AsSpan().ContainsAny('.', ',')))
                {
                    throw Bad(field.Decimals > 0 ? "isn't a number of digits (its decimals are implied)" : "isn't a number");
                }

                var negative = raw[0] == '-';
                var digits = raw.TrimStart('-').Replace(',', '.');
                if (field.Decimals > 0)
                {
                    digits = digits.PadLeft(field.Decimals + 1, '0');
                    digits = digits[..^field.Decimals] + "." + digits[^field.Decimals..];
                }

                if (digits.Replace(".", "", StringComparison.Ordinal).TrimStart('0').Length > 28
                    || !decimal.TryParse((negative ? "-" : "") + digits, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                {
                    throw Bad("has more digits than Verso can keep exactly (28)");
                }

                return JsonValue.Create(number);

            case EdiKind.Date:
                if (!raw.Any(ch => ch is >= '1' and <= '9'))
                {
                    return null; // all zeros: no date
                }

                return DateTime.TryParseExact(raw, field.DatePattern, DateCulture, DateTimeStyles.None, out var date)
                    ? JsonValue.Create(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    : throw Bad($"isn't a date written {field.DatePattern}");

            case EdiKind.DateByCode:
                var (pattern, written) = Component(components, field.Component + 1) switch
                {
                    "101" => ("yyMMdd", "yyyy-MM-dd"),
                    "102" => ("yyyyMMdd", "yyyy-MM-dd"),
                    "203" => ("yyyyMMddHHmm", "yyyy-MM-dd'T'HH:mm"),
                    "204" => ("yyyyMMddHHmmss", "yyyy-MM-dd'T'HH:mm:ss"),
                    _ => throw Bad("has a date format code other than 101, 102, 203 or 204"),
                };
                return DateTime.TryParseExact(raw, pattern, DateCulture, DateTimeStyles.None, out var coded)
                    ? JsonValue.Create(coded.ToString(written, CultureInfo.InvariantCulture))
                    : throw Bad("isn't a date in the format its code names");

            default:
                return JsonValue.Create(raw);
        }
    }

    [GeneratedRegex("^[A-Z]{6}$")]
    private static partial Regex EdiMessageType();

    [GeneratedRegex("^[A-Z0-9]{1,3}:[A-Z0-9]{1,3}$")]
    private static partial Regex EdiVersion();

    [GeneratedRegex("^[A-Z][A-Z0-9]{2}$")]
    private static partial Regex EdiTag();

    [GeneratedRegex(@"^-?[0-9]+([.,][0-9]+)?$")]
    private static partial Regex EdiNumber();

    /// <summary>UNB, the element separator and the syntax identifier; only after the optional UNA at the very start.</summary>
    [GeneratedRegex(@"^[\s\u001A\u00EF\u00BB\u00BF]*(UNA.{6}\s*)?UNB.(?<set>UNO[A-Z])[^A-Z0-9]", RegexOptions.Singleline)]
    private static partial Regex EdiCharacterSet();

    [GeneratedRegex(@"^\[\s*(?<tag>[A-Z][A-Z0-9]{2})\s*(\((?<conditions>[^)]*)\))?\s*=\s*(?<path>[A-Za-z_][A-Za-z0-9_]{0,63}(\.[A-Za-z_][A-Za-z0-9_]{0,63})*)\s*(?<list>\[\])?(?<required>\s+required)?(\s+until(?<until>([\s,]+[A-Z][A-Z0-9]{2})+))?\s*\]$")]
    private static partial Regex EdiHeading();

    [GeneratedRegex(@"^(?<name>[A-Za-z_][A-Za-z0-9_]{0,63})\s*(?<list>\[\])?\s*=\s*(?<tag>[A-Z][A-Z0-9]{2})\s*(\((?<conditions>[^)]*)\))?\s+(?<element>[1-9][0-9]?)(\.(?<component>[1-9][0-9]?))?\s*(\|(?<type>.*))?$")]
    private static partial Regex EdiFieldLine();

    [GeneratedRegex(@"^(?<element>[1-9][0-9]?)(\.(?<component>[1-9][0-9]?))?\s*=\s*(?<value>\S.*)$")]
    private static partial Regex EdiConditionPart();
}
