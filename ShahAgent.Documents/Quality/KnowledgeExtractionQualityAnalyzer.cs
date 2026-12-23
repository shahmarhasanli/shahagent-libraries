using System.Globalization;
using System.Text.Json;

namespace ShahAgent.Documents;

/// <summary>Overall extraction quality of a document.</summary>
public static class KnowledgeExtractionQualityStatus
{
    public const string Good = "good";
    public const string Warning = "warning";
    public const string Poor = "poor";

    public static readonly IReadOnlyList<string> All = [Good, Warning, Poor];

    /// <summary>The canonical status, or null when <paramref name="value"/> is empty or unknown.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        return All.Contains(trimmed) ? trimmed : null;
    }
}

public static class KnowledgeExtractionIssueSeverity
{
    /// <summary>Worth knowing; never changes the document's status.</summary>
    public const string Info = "info";
    public const string Warning = "warning";
    public const string Poor = "poor";
}

/// <summary>Issue codes. The web app has one localized text per code.</summary>
public static class KnowledgeExtractionIssueCodes
{
    public const string GarbledText = "garbled_text";
    public const string Mojibake = "mojibake";
    public const string MissingSpaces = "missing_spaces";
    public const string LetterSpacing = "letter_spacing";
    public const string LowTextDensity = "low_text_density";
    public const string ScannedPagesUnread = "scanned_pages_unread";
    public const string DuplicateChunks = "duplicate_chunks";
    public const string NoStructure = "no_structure";
}

/// <param name="Value">The measured value (a share 0–1, a rate per 1,000 characters, or a count, depending on the code).</param>
/// <param name="Threshold">The limit <paramref name="Value"/> crossed for this severity.</param>
/// <param name="Pages">Pages where the problem shows most, at most <see cref="KnowledgeExtractionQualityAnalyzer.MaxPagesPerIssue"/>; empty for files without pages.</param>
public sealed record KnowledgeExtractionIssue(
    string Code,
    string Severity,
    double Value,
    double Threshold,
    IReadOnlyList<int> Pages);

public sealed record KnowledgeExtractionQualityReport(string Status, IReadOnlyList<KnowledgeExtractionIssue> Issues);

/// <param name="Blocks">The final blocks that were chunked (text layer plus OCR text).</param>
/// <param name="ChunkHashes">Content hash of every chunk, in order.</param>
/// <param name="OcrPages">Pages whose text came from OCR; left out of the text-density check.</param>
/// <param name="IsPdf">The file is a PDF (the text-density check only applies there).</param>
/// <param name="ExpectsHeadings">False for formats that never have headings (CSV), which skips the structure check.</param>
public sealed record KnowledgeExtractionQualityInput(
    IReadOnlyList<DocumentBlock> Blocks,
    IReadOnlyList<string> ChunkHashes,
    int ScannedPageCount,
    int ScannedPagesRead,
    IReadOnlySet<int> OcrPages,
    bool IsPdf,
    bool ExpectsHeadings);

/// <summary>
/// Cheap, deterministic checks on what extraction produced: broken encodings, glued or letter-spaced words, nearly
/// empty PDF pages, unread scanned pages, repeated chunks and missing structure. No AI calls. The result is a warning
/// for people; it never fails ingestion.
/// </summary>
public static class KnowledgeExtractionQualityAnalyzer
{
    public const int MaxPagesPerIssue = 10;

    // garbled_text: share of characters that are signs of a broken extraction (private-use glyphs from fonts with no
    // Unicode map, control characters, unassigned code points, lone surrogates).
    public const double GarbledWarningShare = 0.15;
    public const double GarbledPoorShare = 0.35;
    public const int GarbledMinPageChars = 50;

    /// <summary>A single page is flagged only with at least this many broken characters, so a few odd glyphs never are.</summary>
    public const int GarbledMinBrokenOnPage = 20;

    // mojibake: UTF-8 text decoded as Latin-1 / Windows-1252 ("Ã©", "Ð°", "â€™", "ÅŸ"), per 1,000 characters.
    public const double MojibakeWarningPerThousand = 2;
    public const double MojibakePoorPerThousand = 10;
    public const int MojibakeMinCount = 3;

    // missing_spaces: share of letter-only words of 25+ letters.
    public const int LongWordLength = 25;
    public const double MissingSpacesWarningShare = 0.03;
    public const double MissingSpacesPoorShare = 0.15;
    public const int MissingSpacesMinLongWords = 3;

    // letter_spacing: share of words that sit in runs of 4+ single letters ("H e l l o").
    public const int LetterSpacingMinRun = 4;
    public const double LetterSpacingWarningShare = 0.10;
    public const double LetterSpacingPoorShare = 0.30;

    // Word-based checks need enough words to say anything.
    public const int MinWordsForWordChecks = 50;

    // low_text_density: median characters on PDF pages that have a text layer.
    public const int LowDensityMedianChars = 200;
    public const int LowDensityMinPages = 3;

    // duplicate_chunks: share of chunks that repeat an earlier chunk's text.
    public const double DuplicateWarningShare = 0.20;
    public const double DuplicatePoorShare = 0.50;
    public const int DuplicateMinChunks = 5;

    // no_structure
    public const int NoStructureMinChunks = 10;

    // scanned_pages_unread: poor when fewer than half of the scanned pages were read.
    public const double ScannedPoorReadShare = 0.5;

    /// <summary>Status from issues: poor if any issue is poor or there are 3+ warnings, warning if any, otherwise good.</summary>
    public const int WarningsForPoor = 3;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Lead bytes C2–C5 (Latin-1 Supplement, Latin Extended-A: Turkish ç ş ğ ı İ ö ü), C9 (Azerbaijani ə → "É™"),
    // CA, D0–D1 (Cyrillic), D8–D9 (Arabic), E2 (punctuation: "â€™").
    private static readonly HashSet<char> MojibakeLeads = ['Â', 'Ã', 'Ä', 'Å', 'É', 'Ê', 'Ð', 'Ñ', 'Ø', 'Ù', 'â'];

    // Second character of a two-byte UTF-8 sequence read as Windows-1252 (0x80–0xBF) or Latin-1.
    private static readonly HashSet<char> MojibakeTrails = BuildMojibakeTrails();

    public static KnowledgeExtractionQualityReport Analyze(KnowledgeExtractionQualityInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var issues = new List<KnowledgeExtractionIssue>();
        var pageStats = CollectPageStats(input.Blocks);

        AddIfNotNull(issues, CheckGarbled(pageStats));
        AddIfNotNull(issues, CheckMojibake(pageStats));

        var words = CollectWords(input.Blocks);
        AddIfNotNull(issues, CheckMissingSpaces(words));
        AddIfNotNull(issues, CheckLetterSpacing(words));

        if (input.IsPdf)
        {
            AddIfNotNull(issues, CheckLowDensity(pageStats, input.OcrPages));
        }

        AddIfNotNull(issues, CheckScannedPages(input.ScannedPageCount, input.ScannedPagesRead));
        AddIfNotNull(issues, CheckDuplicates(input.ChunkHashes));

        if (input.ExpectsHeadings)
        {
            AddIfNotNull(issues, CheckStructure(input.Blocks, input.ChunkHashes.Count));
        }

        return new KnowledgeExtractionQualityReport(ResolveStatus(issues), issues);
    }

    public static string ResolveStatus(IReadOnlyCollection<KnowledgeExtractionIssue> issues)
    {
        // Low text density is common in clean slide decks and brochures, so it warns but never adds up to poor.
        var warnings = issues.Count(issue => issue.Severity == KnowledgeExtractionIssueSeverity.Warning
            && issue.Code != KnowledgeExtractionIssueCodes.LowTextDensity);
        var anyWarning = issues.Any(issue => issue.Severity == KnowledgeExtractionIssueSeverity.Warning);
        if (issues.Any(issue => issue.Severity == KnowledgeExtractionIssueSeverity.Poor) || warnings >= WarningsForPoor)
        {
            return KnowledgeExtractionQualityStatus.Poor;
        }

        return anyWarning ? KnowledgeExtractionQualityStatus.Warning : KnowledgeExtractionQualityStatus.Good;
    }

    public static string SerializeIssues(IReadOnlyList<KnowledgeExtractionIssue> issues)
        => JsonSerializer.Serialize(issues, JsonOptions);

    /// <summary>Issues stored on a document; empty for null or unreadable JSON.</summary>
    public static IReadOnlyList<KnowledgeExtractionIssue> DeserializeIssues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<KnowledgeExtractionIssue>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // ---------- checks ----------

    private static KnowledgeExtractionIssue? CheckGarbled(IReadOnlyList<PageStats> pages)
    {
        var total = pages.Sum(page => page.NonSpaceChars);
        if (total < GarbledMinPageChars)
        {
            return null;
        }

        var share = pages.Sum(page => page.BrokenChars) / (double)total;
        var flaggedPages = pages
            .Where(page => page.Page is not null
                && page.NonSpaceChars >= GarbledMinPageChars
                && page.BrokenChars >= GarbledMinBrokenOnPage
                && page.BrokenChars / (double)page.NonSpaceChars > GarbledWarningShare)
            .OrderByDescending(page => page.BrokenChars / (double)page.NonSpaceChars)
            .ToList();
        var flagged = flaggedPages.Select(page => page.Page!.Value).ToList();

        if (share > GarbledPoorShare)
        {
            return Issue(KnowledgeExtractionIssueCodes.GarbledText, KnowledgeExtractionIssueSeverity.Poor, share, GarbledPoorShare, flagged);
        }

        if (share > GarbledWarningShare)
        {
            return Issue(KnowledgeExtractionIssueCodes.GarbledText, KnowledgeExtractionIssueSeverity.Warning, share, GarbledWarningShare, flagged);
        }

        // A few broken pages in an otherwise clean document still deserve a warning; report the worst page's share,
        // since the document-wide share would round to 0%.
        if (flaggedPages.Count > 0)
        {
            var worst = flaggedPages[0].BrokenChars / (double)flaggedPages[0].NonSpaceChars;
            return Issue(KnowledgeExtractionIssueCodes.GarbledText, KnowledgeExtractionIssueSeverity.Warning, worst, GarbledWarningShare, flagged);
        }

        return null;
    }

    private static KnowledgeExtractionIssue? CheckMojibake(IReadOnlyList<PageStats> pages)
    {
        var total = pages.Sum(page => page.NonSpaceChars);
        var count = pages.Sum(page => page.MojibakePairs);
        if (total == 0 || count < MojibakeMinCount)
        {
            return null;
        }

        var perThousand = count * 1000d / total;
        var flagged = pages
            .Where(page => page.Page is not null && page.MojibakePairs > 0)
            .OrderByDescending(page => page.MojibakePairs)
            .Select(page => page.Page!.Value)
            .ToList();

        if (perThousand >= MojibakePoorPerThousand)
        {
            return Issue(KnowledgeExtractionIssueCodes.Mojibake, KnowledgeExtractionIssueSeverity.Poor, perThousand, MojibakePoorPerThousand, flagged);
        }

        return perThousand >= MojibakeWarningPerThousand
            ? Issue(KnowledgeExtractionIssueCodes.Mojibake, KnowledgeExtractionIssueSeverity.Warning, perThousand, MojibakeWarningPerThousand, flagged)
            : null;
    }

    private static KnowledgeExtractionIssue? CheckMissingSpaces(IReadOnlyList<Word> words)
    {
        var letterWords = words.Where(word => word.IsLetters).ToList();
        if (letterWords.Count < MinWordsForWordChecks)
        {
            return null;
        }

        var longWords = letterWords.Where(word => word.Text.Length >= LongWordLength).ToList();
        if (longWords.Count < MissingSpacesMinLongWords)
        {
            return null;
        }

        var share = longWords.Count / (double)letterWords.Count;
        var pages = MostAffectedPages(longWords.Select(word => word.Page));

        if (share > MissingSpacesPoorShare)
        {
            return Issue(KnowledgeExtractionIssueCodes.MissingSpaces, KnowledgeExtractionIssueSeverity.Poor, share, MissingSpacesPoorShare, pages);
        }

        return share > MissingSpacesWarningShare
            ? Issue(KnowledgeExtractionIssueCodes.MissingSpaces, KnowledgeExtractionIssueSeverity.Warning, share, MissingSpacesWarningShare, pages)
            : null;
    }

    private static KnowledgeExtractionIssue? CheckLetterSpacing(IReadOnlyList<Word> words)
    {
        if (words.Count < MinWordsForWordChecks)
        {
            return null;
        }

        var inRuns = new List<Word>();
        var run = new List<Word>();
        int? runBlock = null;

        void Flush()
        {
            if (run.Count >= LetterSpacingMinRun)
            {
                inRuns.AddRange(run);
            }

            run.Clear();
        }

        foreach (var word in words)
        {
            // Runs never cross a block boundary.
            if (word.BlockIndex != runBlock)
            {
                Flush();
                runBlock = word.BlockIndex;
            }

            if (word.Text.Length == 1 && char.IsLetter(word.Text[0]))
            {
                run.Add(word);
            }
            else
            {
                Flush();
            }
        }

        Flush();

        if (inRuns.Count == 0)
        {
            return null;
        }

        var share = inRuns.Count / (double)words.Count;
        var pages = MostAffectedPages(inRuns.Select(word => word.Page));

        if (share > LetterSpacingPoorShare)
        {
            return Issue(KnowledgeExtractionIssueCodes.LetterSpacing, KnowledgeExtractionIssueSeverity.Poor, share, LetterSpacingPoorShare, pages);
        }

        return share > LetterSpacingWarningShare
            ? Issue(KnowledgeExtractionIssueCodes.LetterSpacing, KnowledgeExtractionIssueSeverity.Warning, share, LetterSpacingWarningShare, pages)
            : null;
    }

    private static KnowledgeExtractionIssue? CheckLowDensity(IReadOnlyList<PageStats> pages, IReadOnlySet<int> ocrPages)
    {
        var textPages = pages
            .Where(page => page.Page is { } number && !ocrPages.Contains(number) && page.NonSpaceChars > 0)
            .ToList();
        if (textPages.Count < LowDensityMinPages)
        {
            return null;
        }

        var sorted = textPages.Select(page => page.NonSpaceChars).Order().ToList();
        var median = sorted.Count % 2 == 1
            ? sorted[sorted.Count / 2]
            : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2d;

        if (median >= LowDensityMedianChars)
        {
            return null;
        }

        var sparse = textPages
            .Where(page => page.NonSpaceChars < LowDensityMedianChars)
            .OrderBy(page => page.NonSpaceChars)
            .Select(page => page.Page!.Value)
            .ToList();
        return Issue(KnowledgeExtractionIssueCodes.LowTextDensity, KnowledgeExtractionIssueSeverity.Warning, median, LowDensityMedianChars, sparse);
    }

    private static KnowledgeExtractionIssue? CheckScannedPages(int scannedPageCount, int scannedPagesRead)
    {
        if (scannedPageCount <= 0 || scannedPagesRead >= scannedPageCount)
        {
            return null;
        }

        var unread = scannedPageCount - scannedPagesRead;
        var severity = scannedPagesRead < scannedPageCount * ScannedPoorReadShare
            ? KnowledgeExtractionIssueSeverity.Poor
            : KnowledgeExtractionIssueSeverity.Warning;
        return Issue(KnowledgeExtractionIssueCodes.ScannedPagesUnread, severity, unread, scannedPageCount, []);
    }

    private static KnowledgeExtractionIssue? CheckDuplicates(IReadOnlyList<string> hashes)
    {
        if (hashes.Count < DuplicateMinChunks)
        {
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var repeats = hashes.Count(hash => !seen.Add(hash));
        var share = repeats / (double)hashes.Count;

        if (share > DuplicatePoorShare)
        {
            return Issue(KnowledgeExtractionIssueCodes.DuplicateChunks, KnowledgeExtractionIssueSeverity.Poor, share, DuplicatePoorShare, []);
        }

        return share > DuplicateWarningShare
            ? Issue(KnowledgeExtractionIssueCodes.DuplicateChunks, KnowledgeExtractionIssueSeverity.Warning, share, DuplicateWarningShare, [])
            : null;
    }

    private static KnowledgeExtractionIssue? CheckStructure(IReadOnlyList<DocumentBlock> blocks, int chunkCount)
    {
        if (chunkCount < NoStructureMinChunks || blocks.Any(block => block.Kind == DocumentBlockKind.Heading))
        {
            return null;
        }

        return Issue(KnowledgeExtractionIssueCodes.NoStructure, KnowledgeExtractionIssueSeverity.Info, chunkCount, NoStructureMinChunks, []);
    }

    // ---------- helpers ----------

    private sealed class PageStats(int? page)
    {
        public int? Page { get; } = page;
        public int NonSpaceChars { get; set; }
        public int BrokenChars { get; set; }
        public int MojibakePairs { get; set; }
    }

    private sealed record Word(string Text, int? Page, int BlockIndex, bool IsLetters);

    private static List<PageStats> CollectPageStats(IReadOnlyList<DocumentBlock> blocks)
    {
        var byPage = new Dictionary<int, PageStats>();
        PageStats? unpaged = null;

        foreach (var block in blocks)
        {
            if (string.IsNullOrEmpty(block.Text))
            {
                continue;
            }

            PageStats stats;
            if (block.Page is { } number)
            {
                if (!byPage.TryGetValue(number, out stats!))
                {
                    stats = new PageStats(number);
                    byPage[number] = stats;
                }
            }
            else
            {
                stats = unpaged ??= new PageStats(null);
            }

            var text = block.Text;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    continue;
                }

                stats.NonSpaceChars++;
                if (IsBroken(text, i))
                {
                    stats.BrokenChars++;
                }

                if (i + 1 < text.Length && MojibakeLeads.Contains(c) && MojibakeTrails.Contains(text[i + 1]))
                {
                    stats.MojibakePairs++;
                }
            }
        }

        var result = byPage.Values.OrderBy(stats => stats.Page).ToList();
        if (unpaged is not null)
        {
            result.Add(unpaged);
        }

        return result;
    }

    private static bool IsBroken(string text, int index)
    {
        var c = text[index];

        // Symbol and Wingdings fonts put bullets and check marks at U+F000–U+F0FF (U+F0B7 is the Word bullet). They are
        // real glyphs, not broken text.
        if (c is >= '' and <= '')
        {
            return false;
        }

        switch (CharUnicodeInfo.GetUnicodeCategory(c))
        {
            case UnicodeCategory.PrivateUse:
            case UnicodeCategory.Control:
            case UnicodeCategory.OtherNotAssigned:
                return true;
            case UnicodeCategory.Surrogate:
                // A valid pair is fine (emoji, rare scripts); a lone half is broken.
                if (char.IsHighSurrogate(c))
                {
                    return index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1]);
                }

                return index == 0 || !char.IsHighSurrogate(text[index - 1]);
            default:
                return c == '�';
        }
    }

    private static List<Word> CollectWords(IReadOnlyList<DocumentBlock> blocks)
    {
        var words = new List<Word>();
        for (var b = 0; b < blocks.Count; b++)
        {
            var block = blocks[b];
            if (string.IsNullOrWhiteSpace(block.Text))
            {
                continue;
            }

            foreach (var raw in block.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = raw.Trim(TrimChars);
                if (token.Length == 0)
                {
                    continue;
                }

                // Scripts written without spaces (Chinese, Japanese, Thai…) form long tokens by nature, so they are
                // left out of the word checks.
                if (token.Any(IsSpacelessScript))
                {
                    continue;
                }

                words.Add(new Word(token, block.Page, b, token.All(char.IsLetter)));
            }
        }

        return words;
    }

    private static bool IsSpacelessScript(char c)
        => c is (>= '฀' and <= '໿')   // Thai, Lao
            or (>= 'က' and <= '႟')    // Myanmar
            or (>= 'ក' and <= '៿')    // Khmer
            or (>= '぀' and <= 'ヿ')    // Hiragana, Katakana
            or (>= '㐀' and <= '䶿')    // CJK Extension A
            or (>= '一' and <= '鿿')    // CJK Unified Ideographs
            or (>= '豈' and <= '﫿');   // CJK Compatibility Ideographs

    private static readonly char[] TrimChars = ".,;:!?\"'()[]{}«»“”‘’„-–—|*•…/".ToCharArray();

    private static List<int> MostAffectedPages(IEnumerable<int?> pages)
        => pages
            .Where(page => page is not null)
            .GroupBy(page => page!.Value)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key)
            .Select(group => group.Key)
            .ToList();

    private static KnowledgeExtractionIssue Issue(string code, string severity, double value, double threshold, IReadOnlyList<int> pages)
        => new(
            code,
            severity,
            Math.Round(value, 4),
            threshold,
            pages.Take(MaxPagesPerIssue).Order().ToList());

    private static void AddIfNotNull(List<KnowledgeExtractionIssue> issues, KnowledgeExtractionIssue? issue)
    {
        if (issue is not null)
        {
            issues.Add(issue);
        }
    }

    private static HashSet<char> BuildMojibakeTrails()
    {
        var set = new HashSet<char>();
        for (var c = '\u0080'; c <= '¿'; c++)
        {
            set.Add(c);
        }

        // Windows-1252 characters at 0x80–0x9F.
        foreach (var c in "€‚ƒ„…†‡ˆ‰Š‹ŒŽ‘’“”•–—˜™š›œžŸ")
        {
            set.Add(c);
        }

        return set;
    }
}
