using System.Globalization;
using System.Text.RegularExpressions;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Services;

public class AiAssistantService
{
    public async Task<AiChatResponse> ProcessMessageAsync(int userId, AiChatRequest req, AppDbContext db)
    {
        // Handle explicit confirmation of a pending action
        if (req.ConfirmAction && req.PendingAction != null)
        {
            return await ExecuteConfirmedActionAsync(userId, req.PendingAction, db);
        }

        var msg = req.Message.Trim();
        var lower = msg.ToLowerInvariant();

        // 1. Add a new category command
        var catMatch = Regex.Match(msg, @"(?:add|create)\s+(?:a\s+)?(?:new\s+)?category\s+(?:called|named)?\s*[""']?([a-zA-Z0-9\s\-&]+?)[""']?\.?$", RegexOptions.IgnoreCase);
        if (catMatch.Success)
        {
            var catName = catMatch.Groups[1].Value.Trim();
            var existing = await db.Categories.FirstOrDefaultAsync(c =>
                c.UserId == userId && c.CategoryName.ToLower() == catName.ToLower());
            if (existing != null)
                return new AiChatResponse($"Category '{existing.CategoryName}' already exists.", false, null, existing);

            var pending = new AiPendingAction("CreateCategory", null, catName, null, null, null, null);
            return new AiChatResponse(
                $"Please confirm: Create new expense category '{catName}'?",
                true,
                pending,
                null
            );
        }

        // 2. Compare this month with last month
        if (lower.Contains("compare") && (lower.Contains("month") || lower.Contains("last month")))
        {
            var now = DateTime.Today;
            var curStart = new DateTime(now.Year, now.Month, 1);
            var curEnd = curStart.AddMonths(1).AddDays(-1);
            var prevStart = curStart.AddMonths(-1);
            var prevEnd = curStart.AddDays(-1);

            var curTotal = await db.Expenses
                .Where(e => e.UserId == userId && e.ExpenseDate >= curStart && e.ExpenseDate <= curEnd)
                .SumAsync(e => (decimal?)e.Amount) ?? 0m;

            var prevTotal = await db.Expenses
                .Where(e => e.UserId == userId && e.ExpenseDate >= prevStart && e.ExpenseDate <= prevEnd)
                .SumAsync(e => (decimal?)e.Amount) ?? 0m;

            var diff = curTotal - prevTotal;
            var pct = prevTotal > 0 ? Math.Round((diff / prevTotal) * 100m, 1) : (curTotal > 0 ? 100m : 0m);
            var trend = diff >= 0 ? $"up by ₹{diff:N2} ({pct}%)" : $"down by ₹{Math.Abs(diff):N2} ({Math.Abs(pct)}%)";

            return new AiChatResponse(
                $"This month ({curStart:MMMM yyyy}): ₹{curTotal:N2}. Last month ({prevStart:MMMM yyyy}): ₹{prevTotal:N2}. Your spending is {trend}.",
                false,
                null,
                new { currentMonthTotal = curTotal, previousMonthTotal = prevTotal, difference = diff, percentageChange = pct }
            );
        }

        // 3. Show expenses for today / yesterday
        if (lower.Contains("show") && (lower.Contains("yesterday") || lower.Contains("today")))
        {
            var targetDate = lower.Contains("yesterday") ? DateTime.Today.AddDays(-1) : DateTime.Today;
            var label = lower.Contains("yesterday") ? "yesterday" : "today";

            var items = await db.Expenses
                .Include(e => e.Category)
                .Where(e => e.UserId == userId && e.ExpenseDate == targetDate)
                .OrderByDescending(e => e.ExpenseId)
                .Select(e => new
                {
                    e.ExpenseId,
                    Category = e.Category!.CategoryName,
                    e.Amount,
                    e.Description,
                    e.PaymentMethod,
                    Date = e.ExpenseDate.ToString("yyyy-MM-dd")
                })
                .ToListAsync();

            if (items.Count == 0)
                return new AiChatResponse($"You have no recorded expenses for {label} ({targetDate:dd MMM yyyy}).", false, null, items);

            var total = items.Sum(i => i.Amount);
            return new AiChatResponse(
                $"You had {items.Count} expense(s) {label} ({targetDate:dd MMM yyyy}) totaling ₹{total:N2}.",
                false,
                null,
                items
            );
        }

        // 4. Query spending by category ("How much did I spend on petrol this month?")
        if (lower.Contains("how much") || lower.Contains("total") || lower.Contains("spend on"))
        {
            var categories = await db.Categories.Where(c => c.UserId == userId).ToListAsync();
            var matchedCat = categories.FirstOrDefault(c => lower.Contains(c.CategoryName.ToLowerInvariant()));

            var now = DateTime.Today;
            DateTime start = new DateTime(now.Year, now.Month, 1);
            DateTime end = start.AddMonths(1).AddDays(-1);
            string periodLabel = "this month";

            if (lower.Contains("today"))
            {
                start = end = now;
                periodLabel = "today";
            }
            else if (lower.Contains("yesterday"))
            {
                start = end = now.AddDays(-1);
                periodLabel = "yesterday";
            }
            else if (lower.Contains("this year") || lower.Contains("yearly"))
            {
                start = new DateTime(now.Year, 1, 1);
                end = new DateTime(now.Year, 12, 31);
                periodLabel = $"in {now.Year}";
            }

            var query = db.Expenses.Where(e => e.UserId == userId && e.ExpenseDate >= start && e.ExpenseDate <= end);
            if (matchedCat != null)
            {
                query = query.Where(e => e.CategoryId == matchedCat.CategoryId);
                var total = await query.SumAsync(e => (decimal?)e.Amount) ?? 0m;
                return new AiChatResponse(
                    $"Your total {matchedCat.CategoryName} expenses for {periodLabel} are ₹{total:N2}.",
                    false,
                    null,
                    new { category = matchedCat.CategoryName, period = periodLabel, total }
                );
            }
            else
            {
                var total = await query.SumAsync(e => (decimal?)e.Amount) ?? 0m;
                return new AiChatResponse(
                    $"Your total expenses for {periodLabel} are ₹{total:N2}.",
                    false,
                    null,
                    new { period = periodLabel, total }
                );
            }
        }

        // 5. Record an expense ("I spent ₹400 on petrol today" / "Today I spent 400 on petrol")
        if (lower.Contains("spent") || lower.Contains("paid") || lower.Contains("add expense") || lower.Contains("record"))
        {
            var amountMatch = Regex.Match(msg, @"(?:₹|rs\.?|inr)?\s*(\d+(?:\.\d{1,2})?)", RegexOptions.IgnoreCase);
            decimal? amount = amountMatch.Success && decimal.TryParse(amountMatch.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var a) && a > 0
                ? a
                : null;

            DateTime? expenseDate = null;
            if (lower.Contains("today")) expenseDate = DateTime.Today;
            else if (lower.Contains("yesterday")) expenseDate = DateTime.Today.AddDays(-1);
            else
            {
                var dateMatch = Regex.Match(msg, @"\b(\d{4}-\d{2}-\d{2}|\d{1,2}[/-]\d{1,2}[/-]\d{4})\b");
                if (dateMatch.Success && DateTime.TryParse(dateMatch.Groups[1].Value, out var parsedDate))
                    expenseDate = parsedDate.Date;
            }

            var categories = await db.Categories.Where(c => c.UserId == userId && c.IsActive).ToListAsync();
            var matchedCat = categories.FirstOrDefault(c => lower.Contains(c.CategoryName.ToLowerInvariant()));

            string paymentMethod = "UPI";
            if (lower.Contains("cash")) paymentMethod = "Cash";
            else if (lower.Contains("card") || lower.Contains("credit") || lower.Contains("debit")) paymentMethod = "Card";

            // If amount, date, and category are all clear, save immediately!
            if (amount.HasValue && expenseDate.HasValue && matchedCat != null)
            {
                var now = DateTime.UtcNow;
                var expense = new Expense
                {
                    UserId = userId,
                    CategoryId = matchedCat.CategoryId,
                    Amount = amount.Value,
                    ExpenseDate = expenseDate.Value,
                    Description = msg,
                    PaymentMethod = paymentMethod,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.Expenses.Add(expense);
                await db.SaveChangesAsync();

                return new AiChatResponse(
                    $"Your {matchedCat.CategoryName} expense of ₹{amount.Value:N2} has been recorded for {expenseDate.Value:dd MMM yyyy}.",
                    false,
                    null,
                    new { expense.ExpenseId, Category = matchedCat.CategoryName, expense.Amount, Date = expense.ExpenseDate.ToString("yyyy-MM-dd") }
                );
            }

            // Otherwise, ask for confirmation when required information is ambiguous
            var pending = new AiPendingAction(
                "AddExpense",
                amount,
                matchedCat?.CategoryName,
                matchedCat?.CategoryId,
                expenseDate ?? DateTime.Today,
                msg,
                paymentMethod
            );

            var missing = new List<string>();
            if (!amount.HasValue) missing.Add("amount");
            if (matchedCat == null) missing.Add("category");
            if (!expenseDate.HasValue) missing.Add("date (defaulting to today)");

            return new AiChatResponse(
                $"Before saving, please confirm the {string.Join(", ", missing)} for this expense.",
                true,
                pending,
                null
            );
        }

        return new AiChatResponse(
            "I can help you record expenses (e.g., 'I spent ₹400 on petrol today'), check spending ('How much did I spend on petrol this month?'), view daily expenses ('Show my expenses yesterday'), compare months ('Compare this month with last month'), or add categories ('Add a new category called Bike Maintenance').",
            false,
            null,
            null
        );
    }

    private static async Task<AiChatResponse> ExecuteConfirmedActionAsync(int userId, AiPendingAction action, AppDbContext db)
    {
        if (action.ActionType == "CreateCategory" && !string.IsNullOrWhiteSpace(action.CategoryName))
        {
            var name = action.CategoryName.Trim();
            var exists = await db.Categories.AnyAsync(c => c.UserId == userId && c.CategoryName.ToLower() == name.ToLower());
            if (exists)
                return new AiChatResponse($"Category '{name}' already exists.", false, null, null);

            var cat = new Category
            {
                UserId = userId,
                CategoryName = name,
                Icon = "tag",
                Color = "#6366f1",
                IsActive = true
            };
            db.Categories.Add(cat);
            await db.SaveChangesAsync();
            return new AiChatResponse($"Category '{cat.CategoryName}' has been created.", false, null, cat);
        }

        if (action.ActionType == "AddExpense")
        {
            if (!action.Amount.HasValue || action.Amount.Value <= 0)
                return new AiChatResponse("Cannot save expense without a valid positive amount.", false, null, null);

            if (!action.CategoryId.HasValue)
                return new AiChatResponse("Cannot save expense without a valid category.", false, null, null);

            var cat = await db.Categories.FirstOrDefaultAsync(c => c.CategoryId == action.CategoryId.Value && c.UserId == userId);
            if (cat == null)
                return new AiChatResponse("Selected category was not found.", false, null, null);

            var date = (action.ExpenseDate ?? DateTime.Today).Date;
            var now = DateTime.UtcNow;
            var expense = new Expense
            {
                UserId = userId,
                CategoryId = cat.CategoryId,
                Amount = action.Amount.Value,
                ExpenseDate = date,
                Description = action.Description ?? cat.CategoryName,
                PaymentMethod = action.PaymentMethod ?? "UPI",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Expenses.Add(expense);
            await db.SaveChangesAsync();

            return new AiChatResponse(
                $"Your {cat.CategoryName} expense of ₹{expense.Amount:N2} has been recorded for {date:dd MMM yyyy}.",
                false,
                null,
                new { expense.ExpenseId, Category = cat.CategoryName, expense.Amount, Date = date.ToString("yyyy-MM-dd") }
            );
        }

        return new AiChatResponse("Unsupported action.", false, null, null);
    }
}
