using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System;

namespace Ilmarinen.Server.Services;

/// <summary>
/// When a worker may be handed new jobs, as its operator wrote it: a subset of OSM opening_hours (weekdays, HH:MM-HH:MM spans, off, and the ";" and ", " rule separators), with that format's own semantics, evaluated in the wall time of an IANA zone. A later ";" rule replaces earlier ones for the days it names, overnight hours carried into them from the day before included; a ", " rule adds to them; off closes the days it names; a span whose end is before its start runs past midnight into the next day. Spans are half-open, to the minute.
///
/// The accepted grammar only grows: whatever was ever accepted must keep parsing with the same meaning, since schedules are stored as text. Anything outside it is refused with a message naming what to change. See CLAUDE.md "Worker schedules".
/// </summary>
public sealed class WorkerSchedule
{
    private const int MinutesPerDay = 24 * 60;
    private const int MinutesPerWeek = 7 * MinutesPerDay;

    // A schedule's next change is looked for this far ahead: past a week, so a window that a DST jump skips once is still found the week after.
    private static readonly TimeSpan NextChangeHorizon = TimeSpan.FromDays(15);

    private static readonly string[] DayNames = ["Mo", "Tu", "We", "Th", "Fr", "Sa", "Su"];
    private static readonly Regex TimeShape = new(@"^\d{1,2}:\d{1,2}$", RegexOptions.CultureInvariant);
    private static readonly Regex StrictTime = new(@"^\d\d:\d\d$", RegexOptions.CultureInvariant);

    // Open or not, for each minute of the zone's local week, Monday 00:00 first.
    private readonly bool[] _open;
    private readonly bool _constant;

    private WorkerSchedule(string text, TimeZoneInfo zone, bool[] open, IReadOnlyList<string> warnings)
    {
        Text = text;
        Zone = zone;
        _open = open;
        _constant = open.All(o => o == open[0]);
        Warnings = warnings;
    }

    /// <summary>The text as written, trimmed.</summary>
    public string Text { get; }

    public TimeZoneInfo Zone { get; }

    /// <summary>Things the schedule says that are valid but probably not meant: overnight hours a later rule closes.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>Opens at some point in the week. A schedule that never does holds its worker for good.</summary>
    public bool EverOpen
    {
        get { return _open.Any(o => o); }
    }

    /// <summary>Parses a schedule written in <paramref name="timeZoneId"/>'s wall time; refuses anything outside the grammar, and any zone that isn't an IANA zone this runtime knows, with an <see cref="InvalidSubmissionException"/> saying what to change.</summary>
    public static WorkerSchedule Parse(string text, string timeZoneId)
    {
        var zone = FindZone(timeZoneId);
        var trimmed = text.Trim();
        var rules = new RuleParser(Tokenize(trimmed)).ParseRules();
        var (open, warnings) = Evaluate(rules);
        return new WorkerSchedule(trimmed, zone, open, warnings);
    }

    /// <summary>The zones a schedule may be written in, sorted.</summary>
    public static IReadOnlyList<string> ZoneIds()
    {
        return TimeZoneInfo.GetSystemTimeZones().Where(z => z.HasIanaId).Select(z => z.Id).Order(StringComparer.Ordinal).ToList();
    }

    public bool IsOpen(DateTimeOffset at)
    {
        return _open[MinuteOfWeek(at)];
    }

    private int MinuteOfWeek(DateTimeOffset at)
    {
        var local = TimeZoneInfo.ConvertTime(at, Zone);
        return ((int)local.DayOfWeek + 6) % 7 * MinutesPerDay + local.Hour * 60 + local.Minute;
    }

    /// <summary>The first instant after <paramref name="after"/> at which the schedule opens or closes, on a whole minute; null if it never does.</summary>
    public DateTimeOffset? NextChange(DateTimeOffset after)
    {
        if (_constant)
        {
            return null;
        }

        // Jumps to the next edge of the local week while the zone's offset holds across the jump. Where it doesn't, wall time and UTC part ways at the offset change, and no edge comes before it (until then the wall clock keeps pace), so the search goes on from the change.
        var state = IsOpen(after);
        var t = new DateTimeOffset(after.UtcTicks - after.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero).AddMinutes(1);
        while (t - after <= NextChangeHorizon)
        {
            if (IsOpen(t) != state)
            {
                return t;
            }
            var jump = t.AddMinutes(MinutesToNextEdge(t, state));
            t = Zone.GetUtcOffset(jump) == Zone.GetUtcOffset(t) ? jump : OffsetChange(t, jump);
        }
        return null;
    }

    // The first whole minute in (from, to] at which the zone's offset differs from its offset at from, given that it does by to: a binary search, since an offset changes at most once in the week a jump spans.
    private DateTimeOffset OffsetChange(DateTimeOffset from, DateTimeOffset to)
    {
        var offset = Zone.GetUtcOffset(from);
        var low = 0L;
        var high = (long)(to - from).TotalMinutes;
        while (high - low > 1)
        {
            var mid = (low + high) / 2;
            if (Zone.GetUtcOffset(from.AddMinutes(mid)) == offset)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }
        return from.AddMinutes(high);
    }

    // From t's minute of the local week to the first minute whose state isn't the given one; the schedule isn't constant, so there is one.
    private int MinutesToNextEdge(DateTimeOffset t, bool state)
    {
        var minute = MinuteOfWeek(t);
        var d = 1;
        while (_open[(minute + d) % MinutesPerWeek] == state)
        {
            d++;
        }
        return d;
    }

    private static TimeZoneInfo FindZone(string id)
    {
        if (!string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) && zone.HasIanaId)
        {
            return zone;
        }
        throw new InvalidSubmissionException($"\"{id}\" isn't a time zone this server knows: give an IANA zone name, such as Europe/Helsinki or America/Chicago.");
    }

    private enum RuleKind
    {
        Open,
        Off
    }

    /// <summary>One rule: the days it names (all seven if it named none), the spans it opens (whole days if it gave none), and whether it adds to the rules before it rather than replacing them for its days.</summary>
    private sealed record Rule(IReadOnlyList<int> Days, IReadOnlyList<(int Start, int End)> Spans, RuleKind Kind, bool Additional);

    private static (bool[] Open, IReadOnlyList<string> Warnings) Evaluate(IReadOnlyList<Rule> rules)
    {
        // Each open minute remembers the day whose span opened it, so a rule that closes a day can tell the hours it cuts that ran over from the day before.
        var origin = Enumerable.Repeat(-1, MinutesPerWeek).ToArray();
        // The kind of the last rule to close each minute that ran over from the day before.
        var cutBy = new RuleKind?[MinutesPerWeek];

        foreach (var rule in rules)
        {
            // Every day the rule names is cleared before any is filled, so its own overnight hours into a day it also names survive.
            if (!rule.Additional || rule.Kind == RuleKind.Off)
            {
                foreach (var day in rule.Days)
                {
                    var previous = (day + 6) % 7;
                    for (var m = day * MinutesPerDay; m < (day + 1) * MinutesPerDay; m++)
                    {
                        if (origin[m] == previous)
                        {
                            cutBy[m] = rule.Kind;
                        }
                        origin[m] = -1;
                    }
                }
            }
            if (rule.Kind == RuleKind.Off)
            {
                continue;
            }

            foreach (var day in rule.Days)
            {
                foreach (var (start, end) in rule.Spans)
                {
                    var length = end > start ? end - start : MinutesPerDay - start + end;
                    for (var i = 0; i < length; i++)
                    {
                        origin[(day * MinutesPerDay + start + i) % MinutesPerWeek] = day;
                    }
                }
            }
        }

        // Overnight hours that a later rule closed and nothing reopened, in runs closed by the same kind of rule.
        var warnings = new List<string>();
        for (var day = 0; day < 7; day++)
        {
            var from = -1;
            RuleKind? runKind = null;
            for (var m = 0; m <= MinutesPerDay; m++)
            {
                var kind = m < MinutesPerDay && origin[day * MinutesPerDay + m] == -1 ? cutBy[day * MinutesPerDay + m] : null;
                if (from >= 0 && kind != runKind)
                {
                    warnings.Add(CutWarning(day, from, m, runKind!.Value));
                    from = -1;
                }
                if (kind != null && from < 0)
                {
                    from = m;
                    runKind = kind;
                }
            }
        }

        return (origin.Select(o => o >= 0).ToArray(), warnings);
    }

    private static string CutWarning(int day, int from, int to, RuleKind cutBy)
    {
        var hours = $"{DayNames[day]} {Clock(from)}-{Clock(to)}, carried over from {DayNames[(day + 6) % 7]} night,";
        return cutBy == RuleKind.Off
            ? $"{hours} is closed by \"{DayNames[day]} off\", which closes the whole day, the night before's hours included. To keep them, give {DayNames[day]} its own hours instead, such as \"{DayNames[day]} {Clock(from)}-{Clock(to)}\"."
            : $"{hours} is closed by a later rule that names {DayNames[day]}: a \";\" rule replaces the whole day. Join that rule with \", \" instead to add to the hours.";
    }

    private static string Clock(int minutes)
    {
        return $"{minutes / 60:00}:{minutes % 60:00}";
    }

    private enum TokenKind
    {
        Word,
        Dash,
        Comma,
        Semicolon
    }

    private sealed record Token(TokenKind Kind, string Text);

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            var single = c switch
            {
                '-' => TokenKind.Dash,
                ',' => TokenKind.Comma,
                ';' => TokenKind.Semicolon,
                _ => (TokenKind?)null
            };
            if (single is { } kind)
            {
                tokens.Add(new Token(kind, c.ToString()));
                i++;
                continue;
            }
            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('-' or ',' or ';'))
            {
                i++;
            }
            tokens.Add(new Token(TokenKind.Word, text[start..i]));
        }
        return tokens;
    }

    private static int? DayOf(Token? token)
    {
        if (token is not { Kind: TokenKind.Word })
        {
            return null;
        }
        var index = Array.IndexOf(DayNames, token.Text);
        return index >= 0 ? index : null;
    }

    private static bool IsTime(Token? token)
    {
        return token is { Kind: TokenKind.Word } && TimeShape.IsMatch(token.Text);
    }

    private static bool IsOff(Token? token)
    {
        return token is { Kind: TokenKind.Word, Text: "off" };
    }

    /// <summary>A recursive-descent parser over the tokens, one rule at a time.</summary>
    private sealed class RuleParser
    {
        private readonly List<Token> _tokens;
        private int _at;

        public RuleParser(List<Token> tokens)
        {
            _tokens = tokens;
        }

        private Token? Peek(int ahead = 0)
        {
            return _at + ahead < _tokens.Count ? _tokens[_at + ahead] : null;
        }

        private Token Take()
        {
            return _tokens[_at++];
        }

        public IReadOnlyList<Rule> ParseRules()
        {
            if (_tokens.Count == 0)
            {
                throw new InvalidSubmissionException("The schedule is empty: write the hours the worker may take jobs, such as \"Mo-Fr 18:00-08:00\", or clear it to let the worker take jobs at any time.");
            }

            var rules = new List<Rule> { ParseRule(first: true, additional: false) };
            while (Peek() is { } separator)
            {
                if (separator.Kind == TokenKind.Semicolon)
                {
                    Take();
                    if (Peek() is null or { Kind: TokenKind.Semicolon })
                    {
                        throw new InvalidSubmissionException($"Rule {rules.Count + 1} is empty: remove the extra \";\".");
                    }
                    rules.Add(ParseRule(first: false, additional: false));
                }
                else if (separator.Kind == TokenKind.Comma && DayOf(Peek(1)) != null)
                {
                    Take();
                    rules.Add(ParseRule(first: false, additional: true));
                }
                else
                {
                    throw Unexpected(separator);
                }
            }
            return rules;
        }

        private Rule ParseRule(bool first, bool additional)
        {
            var days = DayOf(Peek()) != null ? ParseDays() : null;
            if (days == null && !first)
            {
                if (IsTime(Peek()))
                {
                    throw new InvalidSubmissionException($"\"{Peek()!.Text}\" starts a rule with no weekdays: only the first rule may leave them out. Name the days, such as \"Mo-Su {Peek()!.Text}...\".");
                }
                throw Unexpected(Peek());
            }

            if (IsOff(Peek()))
            {
                Take();
                return new Rule(days ?? AllDays(), [], RuleKind.Off, additional);
            }
            if (IsTime(Peek()))
            {
                var spans = ParseSpans();
                if (IsOff(Peek()))
                {
                    throw new InvalidSubmissionException("\"off\" after hours isn't supported: close whole days with \"Sa off\", and leave closed hours out of the spans.");
                }
                return new Rule(days ?? AllDays(), spans, RuleKind.Open, additional);
            }
            if (days != null && Peek() is null or { Kind: TokenKind.Semicolon or TokenKind.Comma })
            {
                return new Rule(days, [(0, MinutesPerDay)], RuleKind.Open, additional);
            }
            throw Unexpected(Peek());
        }

        private static IReadOnlyList<int> AllDays()
        {
            return Enumerable.Range(0, 7).ToList();
        }

        private IReadOnlyList<int> ParseDays()
        {
            var days = new SortedSet<int>();
            while (true)
            {
                var from = DayOf(Take())!.Value;
                var to = from;
                if (Peek() is { Kind: TokenKind.Dash })
                {
                    Take();
                    to = DayOf(Peek()) ?? throw new InvalidSubmissionException($"The weekday range starting at {DayNames[from]} has no end: write it as {DayNames[from]}-Fr, say.");
                    Take();
                }
                for (var d = from; ; d = (d + 1) % 7)
                {
                    days.Add(d);
                    if (d == to)
                    {
                        break;
                    }
                }
                if (Peek() is { Kind: TokenKind.Comma } && DayOf(Peek(1)) != null)
                {
                    Take();
                    continue;
                }
                return days.ToList();
            }
        }

        private IReadOnlyList<(int Start, int End)> ParseSpans()
        {
            var spans = new List<(int, int)>();
            while (true)
            {
                var startToken = Take();
                var start = ParseTime(startToken, isEnd: false);
                if (Peek() is not { Kind: TokenKind.Dash })
                {
                    throw new InvalidSubmissionException($"{startToken.Text} needs an end: write a span as {startToken.Text}-18:00, say.");
                }
                Take();
                if (!IsTime(Peek()))
                {
                    throw new InvalidSubmissionException($"The span starting at {startToken.Text} has no end time: write it as {startToken.Text}-18:00, say.");
                }
                var endToken = Take();
                var end = ParseTime(endToken, isEnd: true);
                if (start == end)
                {
                    throw new InvalidSubmissionException($"{startToken.Text}-{endToken.Text} starts and ends at the same time. For a whole day write 00:00-24:00, or name the days with no hours.");
                }
                spans.Add((start, end));
                if (Peek() is { Kind: TokenKind.Comma } && IsTime(Peek(1)))
                {
                    Take();
                    continue;
                }
                return spans;
            }
        }

        private static int ParseTime(Token token, bool isEnd)
        {
            if (!StrictTime.IsMatch(token.Text))
            {
                throw new InvalidSubmissionException($"\"{token.Text}\" isn't a time: write times as HH:MM, with two digits each, such as 08:00.");
            }
            var hours = int.Parse(token.Text[..2], CultureInfo.InvariantCulture);
            var minutes = int.Parse(token.Text[3..], CultureInfo.InvariantCulture);
            if (hours == 24 && minutes == 0)
            {
                if (!isEnd)
                {
                    throw new InvalidSubmissionException("24:00 can only end a span: start at 00:00 instead.");
                }
                return MinutesPerDay;
            }
            if (hours > 23 || minutes > 59)
            {
                throw new InvalidSubmissionException($"\"{token.Text}\" isn't a time of day: hours run 00 to 23 (24:00 may end a span) and minutes 00 to 59. For hours past midnight, end the span earlier than it starts, as in 22:00-02:00.");
            }
            return hours * 60 + minutes;
        }

        private static InvalidSubmissionException Unexpected(Token? token)
        {
            if (token == null)
            {
                return new InvalidSubmissionException("The schedule ends too soon: finish the rule with its hours, such as \"Mo-Fr 18:00-08:00\".");
            }
            if (token.Kind == TokenKind.Word)
            {
                return new InvalidSubmissionException($"\"{token.Text}\" isn't supported here. A schedule is rules separated by \";\", each weekdays (Mo Tu We Th Fr Sa Su, with ranges like Mo-Fr and lists like Sa,Su) followed by HH:MM-HH:MM spans or \"off\", such as \"Mo-Fr 00:00-08:00,18:00-24:00; Sa,Su\".");
            }
            return new InvalidSubmissionException($"\"{token.Text}\" is out of place: a schedule is rules separated by \";\", such as \"Mo-Fr 00:00-08:00,18:00-24:00; Sa,Su\".");
        }
    }
}
