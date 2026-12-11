#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Plugins.Stablecoins.Swap;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Stablecoins.Controllers;

/// <summary>
/// Lists the store's swap invoices whose BTC reached the store's wallet but that expired without counting it, and repairs
/// them: records the confirmed BTC on the invoice and marks it settled when it covers it (which tells the store's shop).
/// Owners only (store settings permission): it changes invoice states.
/// </summary>
[Route("stores/{storeId}/stablecoins/missed")]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[AutoValidateAntiforgeryToken]
public class UIMissedPaymentsController(MissedPaymentFinder finder, ILogger<UIMissedPaymentsController> logger) : Controller
{
    public const string PageView = StablecoinsPlugin.ViewsDirectory + "/MissedPayments.cshtml";
    public const int DefaultDays = 30;

    [HttpGet("")]
    public async Task<IActionResult> MissedPayments(string storeId, DateTimeOffset? since, DateTimeOffset? until, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var from = Since(since, now);
        var search = await finder.Find(storeId, from, until ?? now, cancellationToken);
        return View(PageView, new MissedPaymentsViewModel
        {
            Since = from,
            Until = until,
            Invoices = search.Invoices,
            Checked = search.Checked,
            ContinueBefore = search.ContinueBefore
        });
    }

    [HttpPost("fix")]
    public async Task<IActionResult> Fix(string storeId, string invoiceId, DateTimeOffset? since, DateTimeOffset? until, CancellationToken cancellationToken)
    {
        logger.LogInformation("Fixing missed swap payments of invoice {InvoiceId} in store {StoreId}", invoiceId, storeId);
        var (changed, message) = await finder.Fix(storeId, invoiceId, cancellationToken);
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = changed ? StatusMessageModel.StatusSeverity.Success : StatusMessageModel.StatusSeverity.Warning,
            Message = message
        });
        return RedirectToAction(nameof(MissedPayments), new { storeId, since = since?.ToString("yyyy-MM-dd"), until = Format(until) });
    }

    [HttpPost("fix-all")]
    public async Task<IActionResult> FixAll(string storeId, DateTimeOffset? since, DateTimeOffset? until, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var from = Since(since, now);
        var found = (await finder.Find(storeId, from, until ?? now, cancellationToken)).Invoices;
        var messages = new List<string>();
        var changed = 0;
        foreach (var invoice in found.Where(m => m.Step is MissedStep.Record or MissedStep.Settle))
        {
            try
            {
                var (done, message) = await finder.Fix(storeId, invoice.Invoice.Id, cancellationToken);
                changed += done ? 1 : 0;
                messages.Add(message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not fix missed swap payments of invoice {InvoiceId}", invoice.Invoice.Id);
                messages.Add($"Invoice {invoice.Invoice.Id} could not be fixed: {ex.Message}");
            }
        }
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = messages.Count == changed ? StatusMessageModel.StatusSeverity.Success : StatusMessageModel.StatusSeverity.Warning,
            Message = messages.Count == 0 ? "Nothing to fix." : $"Fixed {changed} of {messages.Count} invoices. " + string.Join(" ", messages)
        });
        return RedirectToAction(nameof(MissedPayments), new { storeId, since = from.ToString("yyyy-MM-dd"), until = Format(until) });
    }

    /// <summary>The start of the search: the date asked for, else the last <see cref="DefaultDays"/> days; never in the future.</summary>
    public static DateTimeOffset Since(DateTimeOffset? asked, DateTimeOffset now)
    {
        var from = asked ?? now.AddDays(-DefaultDays);
        return from > now ? now.AddDays(-DefaultDays) : from;
    }

    /// <summary>The end of a page of older invoices, exact to the moment (round-trip format), so no invoice is skipped.</summary>
    public static string? Format(DateTimeOffset? until) => until?.ToUniversalTime().ToString("O");
}

public class MissedPaymentsViewModel
{
    public DateTimeOffset Since { get; set; }
    /// <summary>Only invoices created up to this moment (a page of older invoices); null for up to now.</summary>
    public DateTimeOffset? Until { get; set; }
    public List<MissedInvoice> Invoices { get; set; } = new();
    /// <summary>How many invoices were checked.</summary>
    public int Checked { get; set; }
    /// <summary>Set when not every invoice was checked: older ones are on the next page, up to this moment.</summary>
    public DateTimeOffset? ContinueBefore { get; set; }
}
