using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace ExpenseTracker.Api.Services;

public class ExcelService
{
    private static readonly string[] MonthNames =
    {
        "january", "february", "march", "april", "may", "june",
        "july", "august", "september", "october", "november", "december"
    };

    private static readonly string[] ShortMonthNames =
    {
        "jan", "feb", "mar", "apr", "may", "jun",
        "jul", "aug", "sep", "oct", "nov", "dec"
    };

    private static readonly string[] SummaryKeywords =
    {
        "total", "grand total", "monthly total", "sum", "subtotal", "petrol summary", "summary"
    };

    public async Task<ExcelPreviewResponse> PreviewWorkbookAsync(
        Stream fileStream,
        string fileName,
        int userId,
        AppDbContext db,
        int? defaultYear = null)
    {
        using var ms = new MemoryStream();
        await fileStream.CopyToAsync(ms);
        var bytes = ms.ToArray();
        var fileHash = ComputeSha256(bytes);

        var fileAlreadyImported = await db.ImportHistories
            .AnyAsync(i => i.UserId == userId && i.FileHash == fileHash && i.ImportStatus != "Failed");

        var userCategories = await db.Categories
            .Where(c => c.UserId == userId && c.IsActive)
            .ToListAsync();

        var existingFingerprints = (await db.Expenses
            .Where(e => e.UserId == userId && e.ImportFingerprint != null)
            .Select(e => e.ImportFingerprint!)
            .ToListAsync()).ToHashSet();

        ms.Position = 0;
        using var workbook = new XLWorkbook(ms);

        var sheetNames = workbook.Worksheets.Select(w => w.Name).ToList();
        var detectedMonthColumns = new List<string>();
        var rawPreviewGrid = new List<List<string>>();
        var candidates = new List<DetectedImportCandidateDto>();

        var ws = workbook.Worksheets.First();
        var usedRange = ws.RangeUsed();
        if (usedRange == null)
        {
            return new ExcelPreviewResponse(fileName, fileHash, fileAlreadyImported, sheetNames, detectedMonthColumns, rawPreviewGrid, candidates);
        }

        int firstRow = usedRange.FirstRow().RowNumber();
        int lastRow = usedRange.LastRow().RowNumber();
        int firstCol = usedRange.FirstColumn().ColumnNumber();
        int lastCol = usedRange.LastColumn().ColumnNumber();

        // Detect month header row (scan top 5 rows)
        var monthColMap = new Dictionary<int, (int Month, string Name)>();
        int headerRow = firstRow;
        for (int r = firstRow; r <= Math.Min(firstRow + 4, lastRow); r++)
        {
            int foundInRow = 0;
            var tempMap = new Dictionary<int, (int Month, string Name)>();
            for (int c = firstCol; c <= lastCol; c++)
            {
                var text = ws.Cell(r, c).GetFormattedString().Trim();
                var mIdx = ParseMonthIndex(text);
                if (mIdx.HasValue)
                {
                    tempMap[c] = (mIdx.Value, CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(mIdx.Value));
                    foundInRow++;
                }
            }
            if (foundInRow >= 2)
            {
                monthColMap = tempMap;
                headerRow = r;
                detectedMonthColumns = monthColMap.Values.Select(v => v.Name).Distinct().ToList();
                break;
            }
        }

        // Build raw preview grid (up to 40 rows x 16 cols)
        for (int r = firstRow; r <= Math.Min(lastRow, firstRow + 39); r++)
        {
            var rowCells = new List<string>();
            for (int c = firstCol; c <= Math.Min(lastCol, firstCol + 15); c++)
            {
                rowCells.Add(ws.Cell(r, c).GetFormattedString().Trim());
            }
            rawPreviewGrid.Add(rowCells);
        }

        // Infer year from filename if present (e.g. "2026.xlsx")
        int? fileYear = defaultYear;
        var yearMatch = Regex.Match(fileName, @"\b(20\d{2})\b");
        if (!fileYear.HasValue && yearMatch.Success)
            fileYear = int.Parse(yearMatch.Groups[1].Value);

        // Scan data rows
        for (int r = headerRow + 1; r <= lastRow; r++)
        {
            // Collect row text to detect summary rows
            var rowTexts = new List<string>();
            for (int c = firstCol; c <= lastCol; c++)
            {
                var val = ws.Cell(r, c).GetFormattedString().Trim();
                if (!string.IsNullOrEmpty(val)) rowTexts.Add(val);
            }
            if (rowTexts.Count == 0) continue;

            var joinedLower = string.Join(" ", rowTexts).ToLowerInvariant();
            bool rowIsSummary = SummaryKeywords.Any(k => joinedLower.Contains(k));
            string? summaryReason = rowIsSummary ? "Detected summary/total row" : null;

            // Check if a row has a leading label like "Petrol" or "Petrol: 2130" with multiple monthly numbers (category summary row)
            var firstCellText = ws.Cell(r, firstCol).GetFormattedString().Trim();
            if (!rowIsSummary && !string.IsNullOrEmpty(firstCellText))
            {
                var leadingLabel = firstCellText.Split(':')[0].Trim();
                var matchedCat = userCategories.FirstOrDefault(cat =>
                    string.Equals(cat.CategoryName, leadingLabel, StringComparison.OrdinalIgnoreCase));
                int numericCellsInRow = 0;
                for (int c = firstCol; c <= lastCol; c++)
                {
                    if (TryGetPositiveDecimal(ws.Cell(r, c), out _) || firstCellText.Contains(':')) numericCellsInRow++;
                }
                if (matchedCat != null && numericCellsInRow >= 3 && monthColMap.Count >= 2)
                {
                    rowIsSummary = true;
                    summaryReason = $"Category summary row ({matchedCat.CategoryName})";
                }
            }

            // Detect unlabeled monthly total rows (e.g. Row 32 where cell values equal column sums or use SUM formulas)
            if (!rowIsSummary && monthColMap.Count >= 2)
            {
                int sumMatches = 0;
                foreach (var colIdx in monthColMap.Keys)
                {
                    var totalCell = ws.Cell(r, colIdx);
                    if (totalCell.HasFormula && totalCell.FormulaA1.Contains("SUM", StringComparison.OrdinalIgnoreCase))
                    {
                        sumMatches++;
                        continue;
                    }
                    if (TryGetPositiveDecimal(totalCell, out var cellVal) && cellVal > 0)
                    {
                        decimal colAboveSum = 0;
                        for (int prevR = headerRow + 1; prevR < r; prevR++)
                        {
                            foreach (var parsed in ParseCellEntries(ws.Cell(prevR, colIdx)))
                                colAboveSum += parsed.Amount;
                        }
                        if (colAboveSum > 0 && Math.Abs(cellVal - colAboveSum) <= 1.0m)
                            sumMatches++;
                    }
                }
                if (sumMatches >= 2)
                {
                    rowIsSummary = true;
                    summaryReason = "Monthly total row";
                }
            }

            // Extract numeric entries from month columns or general columns
            for (int c = firstCol; c <= lastCol; c++)
            {
                var cell = ws.Cell(r, c);
                bool hasFormulaSum = cell.HasFormula && cell.FormulaA1.Contains("SUM", StringComparison.OrdinalIgnoreCase);

                var entries = ParseCellEntries(cell);
                if (entries.Count == 0) continue;

                foreach (var entry in entries)
                {
                    string description = entry.Description;
                    if (string.IsNullOrWhiteSpace(description) && !string.IsNullOrEmpty(firstCellText) && !decimal.TryParse(firstCellText, out _) && c != firstCol)
                    {
                        description = firstCellText;
                    }
                    else if (string.IsNullOrWhiteSpace(description) && c + 1 <= lastCol && !monthColMap.ContainsKey(c + 1))
                    {
                        var rightText = ws.Cell(r, c + 1).GetFormattedString().Trim();
                        if (!string.IsNullOrEmpty(rightText) && !decimal.TryParse(rightText, out _))
                            description = rightText;
                    }

                    AddCandidate(r, c, ws.Name, description, entry.Amount, rowIsSummary || hasFormulaSum,
                        hasFormulaSum ? "Contains SUM formula" : summaryReason);
                }
            }
        }

        return new ExcelPreviewResponse(
            fileName,
            fileHash,
            fileAlreadyImported,
            sheetNames,
            detectedMonthColumns,
            rawPreviewGrid,
            candidates
        );

        void AddCandidate(int r, int c, string sheetName, string desc, decimal amount, bool isSummary, string? reason)
        {
            int? monthNum = monthColMap.TryGetValue(c, out var mInfo) ? mInfo.Month : null;
            string? monthName = monthColMap.TryGetValue(c, out var mInfo2) ? mInfo2.Name : null;

            // Only suggest a date if an explicit date cell exists in the row; do NOT assume row index = day!
            DateTime? explicitDate = TryFindExplicitDateInRow(ws, r, firstCol, lastCol);

            var suggestedCat = SuggestCategory(desc, userCategories);
            var fp = ComputeFingerprint(userId, amount, desc, monthNum, fileYear, r, c);
            bool isDup = existingFingerprints.Contains(fp);

            candidates.Add(new DetectedImportCandidateDto(
                r, c, sheetName, monthName, monthNum, fileYear,
                string.IsNullOrWhiteSpace(desc) ? "Imported Expense" : desc,
                amount, isSummary, reason, explicitDate,
                suggestedCat?.CategoryId, suggestedCat?.CategoryName, isDup
            ));
        }
    }

    public async Task<ImportResultDto> ConfirmImportAsync(ConfirmImportRequest req, int userId, AppDbContext db)
    {
        var history = new ImportHistory
        {
            UserId = userId,
            FileName = req.FileName,
            FileHash = req.FileHash,
            ImportedAt = DateTime.UtcNow,
            TotalRecords = req.Rows.Count,
            SuccessfulRecords = 0,
            FailedRecords = 0,
            ImportStatus = "InProgress"
        };

        var userCategoryIds = (await db.Categories
            .Where(c => c.UserId == userId)
            .Select(c => c.CategoryId)
            .ToListAsync()).ToHashSet();

        var existingFingerprints = (await db.Expenses
            .Where(e => e.UserId == userId && e.ImportFingerprint != null)
            .Select(e => e.ImportFingerprint!)
            .ToListAsync()).ToHashSet();

        var isRelational = db.Database.IsRelational();
        using var tx = isRelational ? await db.Database.BeginTransactionAsync() : null;

        try
        {
            db.ImportHistories.Add(history);
            await db.SaveChangesAsync();

            var recordResults = new List<ImportRecordDto>();
            int successCount = 0;
            int failCount = 0;

            foreach (var row in req.Rows)
            {
                if (row.Amount <= 0)
                {
                    failCount++;
                    var rec = new ImportRecord
                    {
                        ImportId = history.ImportId,
                        SourceRow = row.SourceRow,
                        ImportStatus = "Failed",
                        ErrorMessage = "Amount must be greater than zero."
                    };
                    db.ImportRecords.Add(rec);
                    await db.SaveChangesAsync();
                    recordResults.Add(new ImportRecordDto(rec.ImportRecordId, rec.SourceRow, null, rec.ImportStatus, rec.ErrorMessage));
                    continue;
                }

                if (!userCategoryIds.Contains(row.CategoryId))
                {
                    failCount++;
                    var rec = new ImportRecord
                    {
                        ImportId = history.ImportId,
                        SourceRow = row.SourceRow,
                        ImportStatus = "Failed",
                        ErrorMessage = "Invalid category ID for user."
                    };
                    db.ImportRecords.Add(rec);
                    await db.SaveChangesAsync();
                    recordResults.Add(new ImportRecordDto(rec.ImportRecordId, rec.SourceRow, null, rec.ImportStatus, rec.ErrorMessage));
                    continue;
                }

                var fp = ComputeFingerprint(userId, row.Amount, row.Description ?? string.Empty, row.ExpenseDate.Month, row.ExpenseDate.Year, row.SourceRow, 0, row.ExpenseDate);
                if (existingFingerprints.Contains(fp))
                {
                    failCount++;
                    var rec = new ImportRecord
                    {
                        ImportId = history.ImportId,
                        SourceRow = row.SourceRow,
                        ImportStatus = "SkippedDuplicate",
                        ErrorMessage = "Duplicate expense record already exists."
                    };
                    db.ImportRecords.Add(rec);
                    await db.SaveChangesAsync();
                    recordResults.Add(new ImportRecordDto(rec.ImportRecordId, rec.SourceRow, null, rec.ImportStatus, rec.ErrorMessage));
                    continue;
                }

                var now = DateTime.UtcNow;
                var expense = new Expense
                {
                    UserId = userId,
                    CategoryId = row.CategoryId,
                    Amount = row.Amount,
                    ExpenseDate = row.ExpenseDate.Date,
                    Description = row.Description?.Trim() ?? string.Empty,
                    PaymentMethod = string.IsNullOrWhiteSpace(row.PaymentMethod) ? "UPI" : row.PaymentMethod.Trim(),
                    ImportFingerprint = fp,
                    CreatedAt = now,
                    UpdatedAt = now
                };

                db.Expenses.Add(expense);
                await db.SaveChangesAsync();
                existingFingerprints.Add(fp);

                var successRec = new ImportRecord
                {
                    ImportId = history.ImportId,
                    ExpenseId = expense.ExpenseId,
                    SourceRow = row.SourceRow,
                    ImportStatus = "Success"
                };
                db.ImportRecords.Add(successRec);
                await db.SaveChangesAsync();
                successCount++;
                recordResults.Add(new ImportRecordDto(successRec.ImportRecordId, successRec.SourceRow, expense.ExpenseId, "Success", null));
            }

            history.SuccessfulRecords = successCount;
            history.FailedRecords = failCount;
            history.ImportStatus = failCount == 0 ? "Completed" : (successCount > 0 ? "Partial" : "Failed");
            await db.SaveChangesAsync();

            if (tx != null) await tx.CommitAsync();

            return new ImportResultDto(
                history.ImportId,
                history.FileName,
                history.TotalRecords,
                history.SuccessfulRecords,
                history.FailedRecords,
                history.ImportStatus,
                recordResults
            );
        }
        catch
        {
            if (tx != null) await tx.RollbackAsync();
            throw;
        }
    }

    public byte[] ExportToExcel(List<Expense> expenses)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Expenses");

        ws.Cell(1, 1).Value = "Date";
        ws.Cell(1, 2).Value = "Category";
        ws.Cell(1, 3).Value = "Description";
        ws.Cell(1, 4).Value = "Payment Method";
        ws.Cell(1, 5).Value = "Amount";
        ws.Range(1, 1, 1, 5).Style.Font.Bold = true;

        int row = 2;
        foreach (var e in expenses)
        {
            ws.Cell(row, 1).Value = e.ExpenseDate.ToString("yyyy-MM-dd");
            ws.Cell(row, 2).Value = e.Category?.CategoryName ?? "Other";
            ws.Cell(row, 3).Value = e.Description;
            ws.Cell(row, 4).Value = e.PaymentMethod;
            ws.Cell(row, 5).Value = e.Amount;
            row++;
        }

        ws.Cell(row, 4).Value = "Total";
        ws.Cell(row, 4).Style.Font.Bold = true;
        ws.Cell(row, 5).Value = expenses.Sum(e => e.Amount);
        ws.Cell(row, 5).Style.Font.Bold = true;

        ws.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public byte[] ExportToCsv(List<Expense> expenses)
    {
        var sb = new StringBuilder();
        sb.AppendLine("ExpenseId,Date,Category,Description,PaymentMethod,Amount");
        foreach (var e in expenses)
        {
            var desc = (e.Description ?? string.Empty).Replace("\"", "\"\"");
            var cat = (e.Category?.CategoryName ?? "Other").Replace("\"", "\"\"");
            sb.AppendLine($"{e.ExpenseId},{e.ExpenseDate:yyyy-MM-dd},\"{cat}\",\"{desc}\",{e.PaymentMethod},{e.Amount:F2}");
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public byte[] ExportToPdf(List<Expense> expenses, string userName)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var total = expenses.Sum(e => e.Amount);

        var doc = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(24);
                page.DefaultTextStyle(x => x.FontSize(10));

                page.Header().Column(col =>
                {
                    col.Item().Text("Personal Expense Report").FontSize(18).Bold().FontColor(Colors.Indigo.Darken2);
                    col.Item().Text($"User: {userName}  |  Generated: {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC  |  Total: ₹{total:N2}").FontSize(10).FontColor(Colors.Grey.Darken2);
                });

                page.Content().PaddingVertical(12).Table(table =>
                {
                    table.ColumnsDefinition(columns =>
                    {
                        columns.ConstantColumn(75);
                        columns.ConstantColumn(95);
                        columns.RelativeColumn();
                        columns.ConstantColumn(75);
                        columns.ConstantColumn(75);
                    });

                    table.Header(header =>
                    {
                        header.Cell().Background(Colors.Indigo.Lighten4).Padding(5).Text("Date").Bold();
                        header.Cell().Background(Colors.Indigo.Lighten4).Padding(5).Text("Category").Bold();
                        header.Cell().Background(Colors.Indigo.Lighten4).Padding(5).Text("Description").Bold();
                        header.Cell().Background(Colors.Indigo.Lighten4).Padding(5).Text("Method").Bold();
                        header.Cell().Background(Colors.Indigo.Lighten4).Padding(5).AlignRight().Text("Amount").Bold();
                    });

                    foreach (var e in expenses)
                    {
                        table.Cell().BorderBottom(1).BorderColor(Colors.Grey.Lighten3).Padding(4).Text(e.ExpenseDate.ToString("yyyy-MM-dd"));
                        table.Cell().BorderBottom(1).BorderColor(Colors.Grey.Lighten3).Padding(4).Text(e.Category?.CategoryName ?? "Other");
                        table.Cell().BorderBottom(1).BorderColor(Colors.Grey.Lighten3).Padding(4).Text(e.Description);
                        table.Cell().BorderBottom(1).BorderColor(Colors.Grey.Lighten3).Padding(4).Text(e.PaymentMethod);
                        table.Cell().BorderBottom(1).BorderColor(Colors.Grey.Lighten3).Padding(4).AlignRight().Text($"₹{e.Amount:N2}");
                    }
                });

                page.Footer().AlignCenter().Text(x =>
                {
                    x.Span("Page ");
                    x.CurrentPageNumber();
                    x.Span(" of ");
                    x.TotalPages();
                });
            });
        });

        return doc.GeneratePdf();
    }

    private static int? ParseMonthIndex(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = text.Trim().ToLowerInvariant();
        for (int i = 0; i < 12; i++)
        {
            if (clean == MonthNames[i] || clean == ShortMonthNames[i])
                return i + 1;
        }
        return null;
    }

    private static List<(decimal Amount, string Description)> ParseCellEntries(IXLCell cell)
    {
        var results = new List<(decimal, string)>();
        if (TryGetPositiveDecimal(cell, out var directAmt))
        {
            results.Add((directAmt, string.Empty));
            return results;
        }

        var raw = cell.GetFormattedString().Trim();
        if (string.IsNullOrWhiteSpace(raw)) return results;

        // 1. Match "5266.3(Trip)" -> amount before parentheses, description inside parentheses
        var working = Regex.Replace(raw, @"(\d+(?:\.\d{1,2})?)\s*\(([A-Za-z][^)]*)\)", m =>
        {
            if (decimal.TryParse(m.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var amt) && amt > 0)
                results.Add((amt, m.Groups[2].Value.Trim()));
            return " ";
        });

        // 2. Match "Sallon(100)" or "Finished. Recharged(999)" -> description before parentheses, amount inside
        working = Regex.Replace(working, @"([A-Za-z][A-Za-z0-9\s\._-]*?)\s*\((\d+(?:\.\d{1,2})?)\)", m =>
        {
            if (decimal.TryParse(m.Groups[2].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var amt) && amt > 0)
                results.Add((amt, m.Groups[1].Value.Trim('.', ' ')));
            return " ";
        });

        // 3. Match any remaining standalone numbers (e.g. "1027" in "1027 Sallon(122)", "50" in "50.Finished.Recharged(999)")
        foreach (Match m in Regex.Matches(working, @"(?<!\d)(\d+(?:\.\d{1,2})?)(?!\d)"))
        {
            if (decimal.TryParse(m.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var amt) && amt > 0)
            {
                var leftoverText = Regex.Replace(working, @"\d+(?:\.\d{1,2})?", "").Trim('.', ' ', ':');
                results.Add((amt, results.Count == 0 && !string.IsNullOrWhiteSpace(leftoverText) ? leftoverText : string.Empty));
            }
        }

        return results;
    }

    private static bool TryGetPositiveDecimal(IXLCell cell, out decimal value)
    {
        value = 0;
        if (cell.DataType == XLDataType.Number)
        {
            value = (decimal)cell.GetDouble();
            return value > 0;
        }
        var s = cell.GetFormattedString().Replace("₹", "").Replace(",", "").Trim();
        if (decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out value))
            return value > 0;
        return false;
    }

    private static DateTime? TryFindExplicitDateInRow(IXLWorksheet ws, int row, int firstCol, int lastCol)
    {
        for (int c = firstCol; c <= lastCol; c++)
        {
            var cell = ws.Cell(row, c);
            if (cell.DataType == XLDataType.DateTime)
                return cell.GetDateTime().Date;

            var s = cell.GetFormattedString().Trim();
            if (DateTime.TryParseExact(s, new[] { "yyyy-MM-dd", "dd/MM/yyyy", "dd-MM-yyyy", "dd MMM yyyy" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                return dt.Date;
        }
        return null;
    }

    private static Category? SuggestCategory(string desc, List<Category> categories)
    {
        if (string.IsNullOrWhiteSpace(desc)) return null;
        var lower = desc.ToLowerInvariant();

        var exact = categories.FirstOrDefault(c => lower.Contains(c.CategoryName.ToLowerInvariant()));
        if (exact != null) return exact;

        if (lower.Contains("sallon") || lower.Contains("salon") || lower.Contains("hair"))
            return categories.FirstOrDefault(c => c.CategoryName.Equals("Personal Care", StringComparison.OrdinalIgnoreCase));
        if (lower.Contains("recharg"))
            return categories.FirstOrDefault(c => c.CategoryName.Equals("Mobile Recharge", StringComparison.OrdinalIgnoreCase));
        if (lower.Contains("trip") || lower.Contains("bus") || lower.Contains("train") || lower.Contains("flight"))
            return categories.FirstOrDefault(c => c.CategoryName.Equals("Travel", StringComparison.OrdinalIgnoreCase));
        if (lower.Contains("fuel") || lower.Contains("petrol") || lower.Contains("diesel"))
            return categories.FirstOrDefault(c => c.CategoryName.Equals("Petrol", StringComparison.OrdinalIgnoreCase));

        return null;
    }

    public static string ComputeSha256(byte[] data)
    {
        return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }

    public static string ComputeFingerprint(int userId, decimal amount, string desc, int? month, int? year, int row, int col, DateTime? exactDate = null)
    {
        var datePart = exactDate.HasValue ? exactDate.Value.ToString("yyyy-MM-dd") : $"{year ?? 0}-{month ?? 0}-r{row}-c{col}";
        var raw = $"{userId}|{amount:F2}|{desc.Trim().ToLowerInvariant()}|{datePart}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }
}
