using System.Globalization;
using System.Text.RegularExpressions;
using NPOI.SS.UserModel;
using NPOI.SS.Util;

namespace api.Infrastructure;

/// <summary>从 Excel 里解析出的一条课时记录（一门课在某天某节段）。</summary>
public sealed record ParsedSlot(
    int DayOfWeek,
    int PeriodStart,
    int PeriodEnd,
    string Course,
    string? Teacher,
    string? Location,
    string? Weeks,
    string? Section);

/// <summary>Excel 解析结果。</summary>
public sealed record ParsedTimetable(
    string? Title,
    string? SemesterLabel,
    DateOnly? SuggestedStartDate,
    int MaxSection,
    List<ParsedSlot> Slots,
    /// <summary>文件里自带的作息时间（第 1 节开始，格式 "HH:mm-HH:mm"）；没有则为 null。</summary>
    List<string>? Times = null);

/// <summary>
/// 课表 Excel 解析器（NPOI，支持 .xls / .xlsx）。
///
/// 支持两类常见课表：
///   A. 通用横排：行 = 节次（"1-2节"），列 = 星期一…星期日，单元格多行写 课程/地点/教师
///   B. 教务系统竖排：大节列（上午/下午/晚上）+ 中文小节列（一…十二），
///      单元格为 `课程/课程号/(x-y节)周次/校区 地点/教师/…`，一格可叠多门课
///
/// 解析思路：合并单元格展开成网格 → 自动找表头（星期X）→ 自动选节次列（1-2节 或 一…十二）
/// → 逐格解析 → 相邻同门课合并。算法与前端 TS 版一致。
/// </summary>
public static class TimetableExcelParser
{
    const int MaxSections = 30;

    /// <summary>单次导入允许的网格行列上限：正常课表远小于此，超限直接拒绝（防稀疏行列 OOM）。</summary>
    const int MaxGridRows = 500;
    const int MaxGridColumns = 100;

    /// <summary>周次业务上下限（1..60）。</summary>
    const int MinWeek = 1;
    const int MaxWeek = 60;

    /// <summary>单个单元格「周次」文本长度上限，避免对超长字符串反复跑正则。</summary>
    const int MaxWeeksTextLength = 200;

    static readonly Regex SlashEntryRe = new(
        @"^(.+?)\s*/\s*([A-Za-z]{1,4}\d{4,})\s*/\s*(?:\((\d+)\s*-\s*(\d+)\s*节\))?\s*([^/]*)\s*/\s*([^/]*)\s*/\s*([^/]*)",
        RegexOptions.Compiled);
    static readonly Regex CourseStartRe = new(
        @"^[^/]+\/\s*[A-Za-z]{1,4}\d{4,}\s*\/",
        RegexOptions.Compiled);

    public static ParsedTimetable Parse(Stream stream)
    {
        IWorkbook wb;
        wb = WorkbookFactory.Create(stream);
        var sheet = wb.GetSheetAt(0) ?? throw new InvalidOperationException("Excel 里没有工作表");
        var parsed = ParseSheet(sheet);
        var times = TryExtractTimetable(wb);
        return times is null ? parsed : parsed with { Times = times };
    }

    /// <summary>
    /// 尝试从工作簿里读取「作息时间表」（如「第1节 08:00-08:45」或「1-2节 08:00-09:40」）。
    /// 找不到就返回 null，由上层决定用默认作息还是让用户选/建。
    /// </summary>
    static List<string>? TryExtractTimetable(IWorkbook wb)
    {
        for (var s = 0; s < wb.NumberOfSheets && s < 5; s++)
        {
            var sheet = wb.GetSheetAt(s);
            if (sheet is null) continue;
            var times = ExtractTimetableFromSheet(sheet);
            if (times is not null) return times;
        }
        return null;
    }

    static readonly Regex TimeRangeRegex = new(
        @"([01]?\d|2[0-3])[:：]([0-5]\d)\s*[-~—－–至]\s*([01]?\d|2[0-3])[:：]([0-5]\d)",
        RegexOptions.Compiled);
    static readonly Regex SectionRangeRegex = new(@"第?\s*(\d{1,2})\s*[-~—－–至]\s*(\d{1,2})\s*节", RegexOptions.Compiled);
    static readonly Regex SectionSingleRegex = new(@"第?\s*(\d{1,2})\s*节", RegexOptions.Compiled);
    static readonly Regex ChineseNumberRegex = new(@"^[一二三四五六七八九十]{1,3}$", RegexOptions.Compiled);

    static List<string>? ExtractTimetableFromSheet(ISheet sheet)
    {
        var bySection = new SortedDictionary<int, string>();
        var ordered = new List<(int row, int col, string time)>();
        var maxRow = sheet.LastRowNum;
        for (var r = 0; r <= maxRow; r++)
        {
            var row = sheet.GetRow(r);
            if (row is null) continue;
            var texts = new List<(int col, string text)>();
            for (var c = 0; c < row.LastCellNum; c++)
            {
                var text = row.GetCell(c)?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(text)) texts.Add((c, text));
            }
            if (texts.Count == 0) continue;

            var time = texts.Select(t => NormalizeTimeRange(t.text)).FirstOrDefault(t => t is not null);
            if (time is null) continue;
            ordered.Add((r, texts[0].col, time));

            // 看这一行有没有「第X节 / X-Y节 / 中文数字节次」
            (int start, int end)? section = null;
            foreach (var (_, text) in texts)
            {
                var m = SectionRangeRegex.Match(text);
                if (m.Success)
                {
                    section = (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
                    break;
                }
                m = SectionSingleRegex.Match(text);
                if (m.Success)
                {
                    var value = int.Parse(m.Groups[1].Value);
                    section = (value, value);
                    break;
                }
            }
            if (section is null)
            {
                // 前 3 列里单独的数字 / 中文数字（常见：第一列「1」「一」）
                foreach (var (col, text) in texts.Where(t => t.col <= 2))
                {
                    var value = ParseSimpleSection(text);
                    if (value is > 0) { section = (value.Value, value.Value); break; }
                }
            }
            if (section is null) continue;
            var (start, end) = section.Value;
            if (start < 1 || start > MaxSections) continue;
            end = Math.Min(Math.Max(end, start), MaxSections);
            for (var sec = start; sec <= end; sec++)
                bySection.TryAdd(sec, time);
        }

        if (bySection.Count >= 4)
        {
            // 必须从第 1 节开始且连续，否则视为不是作息表
            var keys = bySection.Keys.ToList();
            if (keys[0] == 1 && keys.Count >= 4 && keys[^1] == keys.Count)
                return keys.Select(k => bySection[k]).ToList();
        }

        // 兜底：没有节次标记，但按行顺序连续出现了 >= 6 个时间段的，按 1..N 处理
        if (ordered.Count >= 6)
        {
            var times = ordered.OrderBy(x => x.row).ThenBy(x => x.col).Select(x => x.time).ToList();
            var starts = times.Select(t => TimeSpan.ParseExact(t[..5], "hh\\:mm", CultureInfo.InvariantCulture)).ToList();
            var increasing = starts.Zip(starts.Skip(1), (a, b) => b > a).All(x => x);
            if (increasing && times.Distinct().Count() == times.Count) return times;
        }
        return null;
    }

    static string? NormalizeTimeRange(string text)
    {
        var m = TimeRangeRegex.Match(text);
        if (!m.Success) return null;
        var h1 = int.Parse(m.Groups[1].Value);
        var m1 = int.Parse(m.Groups[2].Value);
        var h2 = int.Parse(m.Groups[3].Value);
        var m2 = int.Parse(m.Groups[4].Value);
        return $"{h1:00}:{m1:00}-{h2:00}:{m2:00}";
    }

    static int? ParseSimpleSection(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 3) return null;
        if (int.TryParse(trimmed, out var number) && number is >= 1 and <= MaxSections) return number;
        if (!ChineseNumberRegex.IsMatch(trimmed)) return null;
        var value = 0;
        foreach (var ch in trimmed)
        {
            value = ch switch
            {
                '一' => value + 1,
                '二' => value + 2,
                '三' => value + 3,
                '四' => value + 4,
                '五' => value + 5,
                '六' => value + 6,
                '七' => value + 7,
                '八' => value + 8,
                '九' => value + 9,
                '十' => value == 0 ? 10 : value * 10,
                _ => value,
            };
        }
        return value is >= 1 and <= MaxSections ? value : null;
    }

    static ParsedTimetable ParseSheet(ISheet sheet)
    {
        // ---- 0. 网格边界 = 使用区 ∪ 合并区 ----
        // 先看文件声明的行号：伪造 dimension / 稀疏行可以让 LastRowNum 达到 100 万级，
        // 下面的逐行扫描与网格分配都会被几 KB 的 xlsx 拖死，因此在扫描前直接拒绝。
        if (sheet.LastRowNum + 1 > MaxGridRows)
            throw new InvalidOperationException("表格行/列数超出上限（500×100）");

        var merges = new List<CellRangeAddress>();
        for (var i = 0; i < sheet.NumMergedRegions; i++) merges.Add(sheet.GetMergedRegion(i));

        var maxRow = sheet.LastRowNum;
        var maxCol = 0;
        for (var r = 0; r <= sheet.LastRowNum; r++)
        {
            var row = sheet.GetRow(r);
            if (row is not null) maxCol = Math.Max(maxCol, row.LastCellNum - 1);
        }
        foreach (var m in merges)
        {
            maxRow = Math.Max(maxRow, m.LastRow);
            maxCol = Math.Max(maxCol, m.LastColumn);
        }
        if (maxRow < 1 || maxCol < 1) throw new InvalidOperationException("Excel 内容太少，识别不了课表");

        // 分配二维网格前的硬上限：xlsx 理论上允许 1048576 × 16384，直接分配会 OOM。
        if (maxRow + 1 > MaxGridRows || maxCol + 1 > MaxGridColumns)
            throw new InvalidOperationException("表格行/列数超出上限（500×100）");

        var grid = new string[maxRow + 1, maxCol + 1];
        for (var r = 0; r <= maxRow; r++)
            for (var c = 0; c <= maxCol; c++)
                grid[r, c] = sheet.GetRow(r)?.GetCell(c)?.ToString() ?? "";

        // ---- 1. 展开合并单元格 ----
        foreach (var m in merges)
        {
            var v = grid[m.FirstRow, m.FirstColumn];
            for (var r = m.FirstRow; r <= m.LastRow; r++)
                for (var c = m.FirstColumn; c <= m.LastColumn; c++)
                    grid[r, c] = v;
        }


        return ParseGrid(grid, merges
            .Select(m => (m.FirstRow, m.FirstColumn, m.LastRow, m.LastColumn))
            .ToList());
    }

    /// <summary>
    /// 二维文本网格 → 课表。Excel / OCR 共用同一套网格归一化逻辑。
    /// mergeRanges 用于识别「合并区左上角」和跳过横跨多列的标题行；OCR 没有合并信息时传 null。
    /// </summary>
    public static ParsedTimetable ParseGrid(string[,] grid, List<(int r1, int c1, int r2, int c2)>? mergeRanges = null)
    {
        var merges = mergeRanges ?? new List<(int r1, int c1, int r2, int c2)>();
        var maxRow = grid.GetLength(0) - 1;
        var maxCol = grid.GetLength(1) - 1;
        if (maxRow < 1 || maxCol < 1) throw new InvalidOperationException("内容太少，识别不了课表");

        // ---- 2. 表头 / 星期列 ----
        var headerRow = -1;
        for (var r = 0; r <= maxRow && headerRow < 0; r++)
        {
            var hits = 0;
            for (var c = 0; c <= maxCol; c++)
                if (DayOf(grid[r, c]) > 0) hits++;
            if (hits >= 2) headerRow = r;
        }
        if (headerRow < 0) throw new InvalidOperationException("找不到表头：需要至少两个「星期X」列");

        var dayCols = new List<(int col, int day, string label)>();
        for (var c = 0; c <= maxCol; c++)
        {
            var d = DayOf(grid[headerRow, c]);
            if (d > 0) dayCols.Add((c, d, grid[headerRow, c].Trim()));
        }
        if (dayCols.Count < 2) throw new InvalidOperationException("表头里的「星期」列少于 2 个");

        // ---- 3. 自动选节次列 / 大节列 ----
        var firstDayCol = dayCols[0].col;
        var periodCol = AutoPeriodColumn(grid, headerRow, maxRow, firstDayCol);
        var sectionCol = -1;
        if (periodCol > 0 && IsSectionColumn(grid, headerRow, maxRow, periodCol - 1)) sectionCol = periodCol - 1;

        // ---- 4. 行 → 节次 / 大节 ----
        var rowPeriod = new Dictionary<int, (int start, int end)>();
        var rowSection = new Dictionary<int, string>();
        (int start, int end)? last = null;
        var lastSection = "";
        for (var r = headerRow + 1; r <= maxRow; r++)
        {
            (int start, int end)? range;
            if (periodCol >= 0)
            {
                range = ParsePeriod(grid[r, periodCol]) ?? last;
                if (range is not null) last = range;
            }
            else
            {
                range = (r - headerRow, r - headerRow);
            }
            if (range is not null) rowPeriod[r] = range.Value;

            if (sectionCol >= 0)
            {
                var v = grid[r, sectionCol].Trim();
                if (v.Length > 0) lastSection = v;
                if (lastSection.Length > 0) rowSection[r] = lastSection;
            }
        }

        // ---- 5. 逐格解析 ----
        var rawSlots = new List<ParsedSlot>();
        var seen = new HashSet<string>();
        for (var r = headerRow + 1; r <= maxRow; r++)
        {
            if (!rowPeriod.TryGetValue(r, out var rp)) continue;
            foreach (var (col, day, label) in dayCols)
            {
                var raw = grid[r, col].Trim();
                if (raw.Length == 0) continue;

                var merge = merges.FirstOrDefault(m =>
                    r >= m.r1 && r <= m.r2 && col >= m.c1 && col <= m.c2);
                if (merge != default)
                {
                    if (!(merge.r1 == r && merge.c1 == col)) continue; // 被纵向合并覆盖
                    if (merge.c2 - merge.c1 >= 1) continue;            // 横跨多列 = 标题/说明
                }

                foreach (var e in ParseCell(raw))
                {
                    if (string.IsNullOrWhiteSpace(e.Course)) continue;
                    var start = e.PeriodStart ?? rp.start;
                    var end = e.PeriodEnd ?? rp.end;
                    var key = $"{day}:{start}-{end}:{e.Course}:{e.Weeks}";
                    if (!seen.Add(key)) continue;
                    rowSection.TryGetValue(r, out var section);
                    rawSlots.Add(new ParsedSlot(day, start, end, e.Course, e.Teacher, e.Location, e.Weeks, section));
                }
            }
        }

        // ---- 6. 相邻同门课合并 ----
        string GroupKey(ParsedSlot s) => string.Join('\u0001',
            s.DayOfWeek, s.Course, s.Teacher ?? "", s.Location ?? "", s.Weeks ?? "");
        var merged = new List<ParsedSlot>();
        foreach (var group in rawSlots.GroupBy(GroupKey))
        {
            var ordered = group.OrderBy(s => s.PeriodStart).ToList();
            var acc = new List<ParsedSlot>();
            foreach (var slot in ordered)
            {
                if (acc.Count > 0 && slot.PeriodStart <= acc[^1].PeriodEnd + 1)
                {
                    var prev = acc[^1];
                    acc[^1] = prev with { PeriodEnd = Math.Max(prev.PeriodEnd, slot.PeriodEnd) };
                    continue;
                }
                acc.Add(slot);
            }
            merged.AddRange(acc);
        }
        var slots = merged
            .OrderBy(s => s.DayOfWeek)
            .ThenBy(s => s.PeriodStart)
            .ThenBy(s => s.Course, StringComparer.Ordinal)
            .ToList();

        // ---- 7. 标题 / 学期 ----
        (string? title, string? semester, DateOnly? startDate) = ParseHeaderInfo(grid, headerRow);
        var maxSection = slots.Count == 0 ? 0 : slots.Max(s => s.PeriodEnd);

        return new ParsedTimetable(title, semester, startDate, maxSection, slots);
    }


    // ---------- 表头信息 ----------
    static (string? title, string? semester, DateOnly? startDate) ParseHeaderInfo(string[,] grid, int headerRow)
    {
        string? title = null;
        string? semester = null;
        DateOnly? startDate = null;
        var rowCount = grid.GetLength(0);
        var colCount = grid.GetLength(1);
        for (var r = 0; r < Math.Min(headerRow, 4); r++)
        {
            for (var c = 0; c < colCount; c++)
            {
                var text = grid[r, c]?.Trim() ?? "";
                if (text.Length == 0) continue;
                if (title is null && text.Contains("课表") && text.Length <= 80) title = text;
                if (semester is null)
                {
                    var m = Regex.Match(text, @"(\d{4})[-—](\d{4})\s*(?:学年|年)?\s*(第?[一二1-2]学期)");
                    if (m.Success)
                    {
                        semester = $"{m.Groups[1].Value}-{m.Groups[2].Value}学年{m.Groups[3].Value}";
                        var firstYear = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                        var isFirst = m.Groups[3].Value.Contains('一') || m.Groups[3].Value.Contains('1');
                        startDate = isFirst
                            ? new DateOnly(firstYear, 9, 1)
                            : new DateOnly(firstYear + 1, 2, 20);
                    }
                }
            }
        }
        return (title, semester, startDate);
    }

    // ---------- 单元格解析 ----------
    sealed record Entry(
        string Course,
        string? Teacher,
        string? Location,
        string? Weeks,
        int? PeriodStart,
        int? PeriodEnd);

    static List<Entry> ParseCell(string raw)
    {
        var text = raw.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (text.Length == 0) return new List<Entry>();

        // 教务系统格式：含分隔符 / 且出现课程号
        if (text.Contains('/') && Regex.IsMatch(text, @"[A-Za-z]{1,4}\d{4,}"))
        {
            var groups = new List<string>();
            foreach (var line in text.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                if (groups.Count == 0 || CourseStartRe.IsMatch(line)) groups.Add(line);
                else groups[^1] += line; // 折行拼回去
            }
            var entries = new List<Entry>();
            foreach (var entry in groups)
            {
                var m = SlashEntryRe.Match(entry);
                if (!m.Success)
                {
                    entries.Add(new Entry(entry, null, null, null, null, null));
                    continue;
                }
                var weeks = m.Groups[5].Value.Trim();
                entries.Add(new Entry(
                    m.Groups[1].Value.Trim(),
                    m.Groups[7].Value.Trim() is { Length: > 0 } t ? t : null,
                    NormalizeLocation(m.Groups[6].Value),
                    weeks.Length > 0 ? weeks : null,
                    m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : null,
                    m.Groups[4].Success ? int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) : null));
            }
            return entries;
        }

        // 通用格式：多行 = 课程/地点/教师；单行 "课程/地点/教师"
        var lines = text.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        if (lines.Length == 1 && lines[0].Contains('/'))
        {
            var parts = lines[0].Split('/').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            return new List<Entry>
            {
                new(parts[0], parts.Length > 2 ? parts[2] : null, parts.Length > 1 ? parts[1] : null, null, null, null)
            };
        }
        if (lines.Length == 0) return new List<Entry>();
        return new List<Entry>
        {
            new(lines[0], lines.Length > 2 ? lines[2] : null, lines.Length > 1 ? lines[1] : null, null, null, null)
        };
    }

    static string? NormalizeLocation(string value)
    {
        var text = value.Trim();
        if (text.Length == 0) return null;
        var stripped = Regex.Replace(text, @"^[\u4e00-\u9fa5]{2,8}校区\s*", "").Trim();
        return stripped.Length > 0 ? stripped : text;
    }

    // ---------- 节次 / 星期 / 大节 ----------
    static int DayOf(string label)
    {
        var m = Regex.Match(label, @"星期\s*([一二三四五六日天])");
        if (!m.Success) return 0;
        return "一二三四五六日天".IndexOf(m.Groups[1].Value) switch
        {
            0 => 1, 1 => 2, 2 => 3, 3 => 4, 4 => 5, 5 => 6, _ => 7,
        };
    }

    static (int start, int end)? ParsePeriod(string label)
    {
        var text = label.Trim();
        if (text.Length == 0) return null;
        var nums = Regex.Matches(text, @"\d+").Select(x => int.Parse(x.Value, CultureInfo.InvariantCulture)).ToList();
        if (nums.Count > 0)
        {
            var start = nums.Min();
            var end = nums.Max();
            if (start < 1 || end > MaxSections) return null; // 表尾说明行里的年份
            return (start, end);
        }
        if (Regex.IsMatch(text, @"^[一二三四五六七八九十]+$"))
        {
            var n = CnToNumber(text);
            if (n >= 1 && n <= MaxSections) return (n, n);
        }
        return null;
    }

    static int CnToNumber(string text)
    {
        var s = text.Trim();
        if (s.Length == 0) return 0;
        if (s == "十") return 10;
        var idx = s.IndexOf('十');
        if (idx >= 0)
        {
            var head = s[..idx];
            var tail = s[(idx + 1)..];
            var tens = head.Length > 0 ? "一二三四五六七八九".IndexOf(head[0]) + 1 : 1;
            var ones = tail.Length > 0 ? "一二三四五六七八九".IndexOf(tail[0]) + 1 : 0;
            return tens * 10 + ones;
        }
        return "一二三四五六七八九".IndexOf(s[0]) + 1;
    }

    static int AutoPeriodColumn(string[,] grid, int headerRow, int maxRow, int firstDayCol)
    {
        var best = -1;
        double bestScore = 0;
        for (var c = 0; c < firstDayCol; c++)
        {
            int nonEmpty = 0, parsed = 0;
            for (var r = headerRow + 1; r <= maxRow; r++)
            {
                var v = grid[r, c].Trim();
                if (v.Length == 0) continue;
                nonEmpty++;
                if (ParsePeriod(v) is not null) parsed++;
            }
            if (nonEmpty < 2) continue;
            var score = (double)parsed / nonEmpty;
            if (score >= bestScore)
            {
                bestScore = score;
                best = c;
            }
        }
        return bestScore >= 0.5 ? best : -1;
    }

    static bool IsSectionColumn(string[,] grid, int headerRow, int maxRow, int c)
    {
        if (c < 0) return false;
        int hits = 0, total = 0;
        for (var r = headerRow + 1; r <= maxRow; r++)
        {
            var v = grid[r, c].Trim();
            if (v.Length == 0) continue;
            total++;
            if (Regex.IsMatch(v, "^(上午|下午|晚上|中午|早晨)$")) hits++;
        }
        return total >= 2 && (double)hits / total >= 0.6;
    }

    // ---------- 周次 ----------
    /// <summary>
    /// "1-4周,6-17周" / "8周" / "1-3周,6周,9-17周(单)" → 周次集合；解析不了返回 null。
    ///
    /// <para>
    /// 安全约束：周次必须落在 <see cref="MinWeek"/>..<see cref="MaxWeek"/>（1..60）内。
    /// 旧实现对 <c>1-2000000000周</c> 会执行 20 亿次循环并向 SortedSet 插入，
    /// 一个几 KB 的 xlsx 就能把进程 CPU / 内存打满（审计 BIZ-02 / G5）；
    /// 超界 / 倒序 / 非法数字一律跳过，最终集合为空时返回 null。
    /// </para>
    /// </summary>
    public static List<int>? ParseWeekList(string? weeks)
    {
        if (string.IsNullOrWhiteSpace(weeks)) return null;
        if (weeks.Length > MaxWeeksTextLength) return null;

        var text = weeks.Replace("周", "").Replace(" ", "").Replace("\u3000", "");
        if (text.Length == 0) return null;
        var set = new SortedSet<int>();
        var matched = false;
        foreach (Match m in Regex.Matches(text, @"(\d+)(?:-(\d+))?(?:\((单|双)\)|(单|双))?"))
        {
            matched = true;
            if (!int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var a))
                continue;

            var b = a;
            if (m.Groups[2].Success &&
                !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out b))
                continue;

            // 超界 / 倒序一律跳过：属于非法数据，不能因为一个单元格把整份文件判为失败，
            // 也不能让循环次数由文件内容决定。
            if (a < MinWeek || b < MinWeek || a > MaxWeek || b > MaxWeek || b < a)
                continue;

            var parity = m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value;
            for (var w = a; w <= b; w++)
            {
                if (parity == "单" && w % 2 == 0) continue;
                if (parity == "双" && w % 2 == 1) continue;
                set.Add(w);
            }
        }
        return matched && set.Count > 0 ? set.ToList() : null;
    }

    /// <summary>默认作息时间（没有来源数据时使用；第 1 节 08:00 起，上午 4 节 / 下午 4 节 / 晚上 4 节）。</summary>
    public static List<string> DefaultTimetable(int sectionCount)
    {
        var blocks = new[]
        {
            ("08:00", "08:45"), ("08:55", "09:40"), ("10:00", "10:45"), ("10:55", "11:40"),
            ("14:00", "14:45"), ("14:55", "15:40"), ("16:00", "16:45"), ("16:55", "17:40"),
            ("19:00", "19:45"), ("19:55", "20:40"), ("20:50", "21:35"), ("21:45", "22:30"),
        };
        var list = new List<string>();
        for (var i = 0; i < sectionCount; i++)
        {
            if (i < blocks.Length) list.Add($"{blocks[i].Item1}-{blocks[i].Item2}");
            else
            {
                // 超长课表：从最后一节顺延 45 分钟 + 10 分钟课间
                var lastStart = TimeOnly.ParseExact(blocks[^1].Item1, "HH:mm", CultureInfo.InvariantCulture);
                var offset = (i - blocks.Length + 1) * 55;
                var start = lastStart.AddMinutes(offset);
                list.Add($"{start:HH:mm}-{start.AddMinutes(45):HH:mm}");
            }
        }
        return list;
    }
}
