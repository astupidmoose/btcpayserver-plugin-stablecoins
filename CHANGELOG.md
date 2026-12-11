# Changelog

## 0.13.9

- **Monero (Pegasus Swap) invoices show as Processing again as soon as Pegasus Swap has the customer's XMR**, as they did up to 0.13.4, and settle once the BTC arrives with the store's confirmations *(changes how payments are confirmed)*. Since 0.13.5 the invoice stayed "New" until the BTC itself arrived, which can be well after the customer paid.
  - While the swap runs, a "pending payment" for the BTC the order promised is recorded on the invoice. BTCPay shows the invoice as Processing (paid, not settled) and tells the shop: for WooCommerce, the BTCPay "Processing" status must stay mapped to an order status that does not ship (the BTCPay default is "On hold").
  - **The pending payment never settles the invoice.** BTCPay settles an invoice only when its confirmed payments cover the amount due, and the pending payment is never confirmed. The invoice settles on the real BTC once it has the store's confirmations (2 at the "low-medium" speed). If the BTC never confirms within the store's monitoring time, the invoice turns Invalid, as for any BTC payment.
  - **A short payout leaves the invoice short, not settled.** Once the BTC Pegasus Swap says it paid out has confirmed, the pending payment stops counting; if that BTC is less than the amount due, BTCPay puts the invoice back to waiting for the rest (paid partial), and it expires as such. The same happens if the order is refunded, goes overdue or has not paid out within a day.
  - XMR that Pegasus Swap only reports after the invoice expired gets no pending payment: a warning in the invoice log says so. When the BTC arrives the invoice shows as paid late; settle it from Other Chains → Missed swap payments once the BTC has its confirmations.
  - If the pending payment cannot be written (a database error), the invoice is kept open as in 0.13.5 to 0.13.8, and writing it is retried every 30 seconds.

## 0.13.8

- **New page to repair swap invoices that expired with their BTC already in the wallet:** Other Chains → Missed swap payments *(changes how payments are confirmed: records payments on expired invoices and marks invoices settled)*. On BTCPay 2.5 with plugin 0.13.6 or older, every swap payment reached the store's wallet but its invoice expired unpaid, and BTCPay does not go back to expired invoices. The page lists the store's expired swap invoices (last 30 days by default) whose address received BTC the invoice does not show, and invoices already paid late by swap BTC. **Fix** (or **Fix all**) records the BTC on the invoice, the same way as BTC seen on arrival, and marks the invoice settled when its swap BTC, all confirmed, covers it; BTCPay then tells the shop (for example WooCommerce) the order is paid.
  - Only BTC with the store's required confirmations, and at least one, is recorded: an expired invoice is no longer watched for a replaced payment. Unconfirmed BTC is listed as waiting.
  - Before settling, the page checks every payment the invoice counts against the store's wallet on the node, not the saved payment state: each must be swap BTC the wallet received at that invoice's address, for the same amount, with the required confirmations. A payment that was replaced, or one from another payment method, leaves the invoice for the merchant. Saved confirmations that are behind the node are brought up to date first.
  - A partly paid invoice is not settled: it is left as paid partial for the merchant to decide. The amount check uses the invoice's current totals, not only the status BTCPay saved, and the page waits for BTCPay to finish counting the payments (refusing to settle if it does not finish in time). It reads the invoice back after marking it, and says so on the page and in the invoice log if BTCPay overwrote the mark.
  - The settled mark is written only if the invoice is still paid late, still covered, and has exactly the payments that were checked (amount, status and confirmations), in one database transaction that locks the invoice and its payments first. If anything changed in between, nothing is written and the shop is not told the order is paid: the page says to try again. BTCPay's own "Mark as settled" does not check this, and also accepts partly paid invoices. If the database connection fails just after the mark was saved, the page still reports it settled and the shop is told once; a merchant's own mark in the meantime is not taken for it.
  - A recorded swap payment that BTCPay stopped counting (it looked replaced) but that the node now has with the required confirmations is brought up to date, not recorded twice.
  - Every invoice since the chosen date is checked, in chunks; past 5,000 invoices the page links to the older ones.
  - Invoices already marked settled by hand get their BTC recorded too, so they show the payment; their status is not changed.
  - Every recorded payment and every invoice marked settled is written in the invoice log. Store owners only.
  - Use it rather than BTCPay's own "Mark as settled" for these invoices: marking alone leaves the BTC payment off the invoice, so the invoice, its payment details and the wallet's labels don't show what was received. The invoice error log added in 0.13.7 now points to this page.

## 0.13.7

- **Works on BTCPay Server 2.5.** BTCPay 2.5 changed two of its wallet's transaction lookups, which the plugin used to record the BTC a swap delivers *(changes how payments are confirmed: how the BTC is read, not which BTC counts)*. On 2.5, every LI.FI, NEAR Intents and Pegasus Swap payment failed to record: the BTC reached the store's wallet, but the invoice never counted it and expired unpaid. The plugin now reads transactions straight from NBXplorer, as BTCPay's own lookups do, and is built and tested against BTCPay 2.5.0. Checked to load on 2.4.5 and 2.5.0.
  - Invoices that expired this way are not fixed by the update: use the Missed swap payments page from 0.13.8, not BTCPay's "Mark as settled", which leaves the BTC payment off the invoice.
  - BTC that reaches a swap invoice but cannot be recorded is now said once on the invoice (an error in its log), not only in the server log.

## 0.13.6

- **NEAR Intents wallet payments pick up the invoice's saved deposits first**, as the exchange-deposit checkout does since 0.13.5 *(changes which deposit address is shown)*. Before, pressing Pay right after a restart (before the saved deposits were picked up) made a new deposit, and saving it replaced the invoice's saved list: earlier deposits were no longer followed, and one made minutes before was not reused. Funds were never at risk (every deposit pays the invoice's own BTC address), but a payment could go unlogged. Found by Baron Laszlo's secondary audit.
  - Saving an invoice's deposits now keeps every deposit already saved on it, even one not in memory.
  - An invoice whose saved deposits cannot be read gets no new wallet deposit until they can.
  - A reported wallet transaction is matched against the invoice's saved deposits too.
  - Each deposit's creation time is now saved with it, so pressing Pay again within five minutes after a restart reuses the same deposit. Deposits saved by earlier versions have no time and are not reused (a new one is made, as before).

## 0.13.5

Fixes from Baron Laszlo's code audit (December 2026).

- **API keys are now saved encrypted and never sent back to the browser.** The NEAR Intents API key and the Pegasus Swap secret were saved as plain text in the database and written back into the settings page. They are now encrypted with BTCPay's data-protection key ring, like Sweep & Sell's exchange keys. The settings page only says that a key is saved: leave the field empty to keep it, enter a new one to replace it, or tick Remove to delete it. Keys saved by earlier versions are encrypted once on startup. A database restored on another server cannot decrypt them, so the keys must be entered again there. The LI.FI key and the Pegasus Swap public key aren't secret: the LI.FI key is sent to every checkout anyway. Both stay as they are.
  - BTCPay's API now refuses a payment method config that carries the NEAR Intents key, as it already did for the Pegasus Swap keys. The checkout no longer falls back to a key found in a payment method config.
- **NEAR Intents exchange deposits get the same safeguards as wallet and Monero payments** *(changes how payments are confirmed to the customer: which deposit address is shown)*:
  - The deposit address from NEAR Intents must be an address of the network the customer sends on. Anything else is refused and never shown.
  - A new deposit address is shown only after it is saved on the invoice. If saving fails, the checkout keeps saying "preparing" and saves that same quote again, never a new one, so a restart can't forget an address the customer was given.
  - Resuming deposits at startup is retried until it succeeds (it was tried once). An invoice whose saved deposits can't be read gets no new deposit until they can.
  - The checkout first picks up the deposits already saved on the invoice. An invoice dropped from memory (after 12 idle hours, or not picked up at startup) no longer gets a second deposit address while the first may still be paid.
- **BTC addresses are reserved only for payment methods actually offered.** The invoice's BTC address was reserved before checking whether the method could be offered at all (dust amounts, top-up invoices, Monero outside Pegasus Swap's limits). Every such invoice used up an address of the store's wallet. The checks now come first.
- **Refund addresses:**
  - A Tron refund address must now match its checksum, so one mistyped character no longer passes and loses every Tron refund.
  - A Solana address must decode to 32 bytes.
- **Public checkout endpoints:**
  - A wallet payment through NEAR Intents can come only from a chain the store has switched on.
  - Customer transaction reports are taken only while the invoice is open or being paid, or up to 2 hours after it expired. Old invoice ids can no longer fill the transaction checker's queue.
- **Smaller fixes:**
  - Calls to NEAR Intents, LI.FI and Pegasus Swap give up after 30 seconds instead of 100, and their connections are renewed every 5 minutes, so a changed DNS address is picked up.
  - A Pegasus Swap deposit address is saved and shown exactly as checked, without stray whitespace.
  - The wallet panel is no longer mounted after the checkout has closed.

## 0.13.4

- **Fix: a Monero payment could leave an invoice short when Pegasus Swap paid less than its order said.** The plugin asked the customer for the XMR that Pegasus Swap's fixed-rate order quoted, and trusted the BTC the order promised. When Pegasus Swap's quote was better than the market and it then paid at its real rate, the invoice ended up short, after it had already shown as paid in full.
  - **The XMR asked is now never less than the market amount.** It always covers the BTC due (plus the store's buffer) at the market price less 3%. The market price is the lower of the invoice's own XMR rate (the store's rate source) and Pegasus Swap's public price list. When Pegasus Swap's own estimate already asks more, that is used. Customers may pay somewhat more XMR than before; the store no longer takes the loss.
  - **No market price, no Monero.** If neither price can be had, no order is made and the checkout says Monero is unavailable.
  - **An order that asks for less XMR than that floor is never shown.**
  - **Only the BTC that arrives can pay the invoice.** While Pegasus Swap swaps the customer's XMR, the invoice is now kept open (its expiry is moved an hour at a time, for at most a day, and its monitoring is never shortened) instead of recording a "pending payment" for the BTC the order promised. A payout smaller than promised leaves the invoice short, never paid in full first. The invoice stays "New" while the swap runs, and turns Processing and Settled with the BTC, like any BTC payment.
  - XMR that Pegasus Swap only reports after the invoice expired is logged as a warning; when the BTC arrives, the invoice shows as paid late, to be marked settled if the customer paid in time.
  - Pending payments recorded by earlier versions are still kept in line and retired as before.
  - The invoice log says when the XMR asked was raised above Pegasus Swap's estimate, and which market price each order was checked against.

## 0.13.3

- **Fix: a Monero payment that arrived after its swap went overdue was counted twice.** When the customer's XMR reached Pegasus Swap after the order was marked overdue, the plugin recorded a pending payment for the BTC to come, but a leftover "retired" mark from the overdue phase meant that pending payment was never watched. Once the real BTC arrived and settled, both counted: the invoice showed as overpaid, with a "Pending, Pegasus Swap order …" row that never went away. A newly recorded pending payment now clears that mark, so it stops counting as soon as settled BTC replaces it.
- **Repairs invoices already affected.** After the update, a saved order that paid out but still has a pending payment counting is checked again: the pending payment stops counting once settled BTC on the invoice covers it, or when the order's 24-hour follow time is over.
- Clearer log text when a pending payment counts again, and when one is retired after an order paid out and its follow time ended.

## 0.13.2

- **Every NEAR Intents payment now has its tracker link in the invoice log.** The log line with the deposit address, and each status change (INCOMPLETE_DEPOSIT, SUCCESS, REFUNDED and so on), ends with "Track it:" and the payment's page on NEAR Intents' public explorer, which shows what NEAR counted as deposited, the swap, the BTC payout and any refund.
- **The logged deposit deadline is now the one NEAR Intents refunds at.** It showed the deadline from the quote, which can be days later (when the deposit address goes inactive), while NEAR Intents refunds what hasn't been swapped at the deadline the plugin asks for. Only the log text changes; tracking is unchanged.

## 0.13.1

- **Fix: Solana payments through NEAR Intents failed with "Solana error #8100002".** The wallet panel built the Solana transfer with the first RPC endpoint LI.FI lists, `api.mainnet-beta.solana.com`, which refuses requests from web pages (HTTP 403). Every NEAR Intents payment of SOL or a Solana token failed before the wallet was asked to sign; payments routed through LI.FI were not affected. Each RPC call now goes to the first endpoint that answers (a known-good public endpoint, then LI.FI's, then the official one). Only an endpoint failure moves on; an answer from the chain is final.
- Solana library errors are shown in plain words instead of a bare error code.

## 0.13.0

- **NEAR Intents in the wallet checkout, as backup and when cheaper:** for the token the customer picks, the panel asks LI.FI and NEAR Intents what it must be to deliver the BTC due, and shows and pays the lower one. Same panel, same single signature: a NEAR Intents payment is a plain transfer from the wallet to a one-time deposit address made for this invoice. Makes tokens LI.FI cannot route payable (most of Solana and Tron), and is often cheaper (about 3% instead of about 5% for SOL on a ~$75 order in testing).
  - Refunds of a NEAR Intents wallet payment (too late, too little, any excess) go to the customer's own wallet, not the store's refund address.
  - The deposit is saved on the invoice before its address is used, and followed like the exchange deposits, across restarts. Pressing Pay again within five minutes reuses it.
  - A token is matched by chain, exact contract and decimals; anything ambiguous, deprecated or with a memo is not offered through NEAR Intents.
  - On for every store; "Also price wallet payments with NEAR Intents" switches it off.
- **Panel tests:** the offer choice and the Solana transfer encoding have their own tests (`npm test` in `client/`), run by CI.
- **Dependency:** `follow-redirects` pinned to 1.16.3 (GHSA-mrwp-f3q8-3g9p in 1.16.0-1.16.1, through tronweb's axios).

## 0.12.2

- **Earlier swaps become searchable:** once after the update, swaps checked before 0.12.1 that LI.FI reported failed or refunded become searchable by their transaction hash and the customer's wallet. Each is asked about again and follows the same rules as a new swap. Before, only swaps checked after the update were covered.
- **Wallets in either spelling:** invoice search is case-sensitive. A customer's EVM wallet is now searchable both in lower case and checksummed (mixed case, as wallets and the invoice log show it), for new swaps and, through the same one-time pass, earlier ones.

## 0.12.1

First release from `main` with every feature merged. Builds 0.12.0 and earlier were made from feature branches.

- **Monero (Pegasus Swap), new:** customers can pay with XMR. This is its own payment method, `PEGASUS_MONERO`. Each invoice gets a fixed-rate Pegasus Swap order that pays the BTC due to a fresh address from the store's own BTC wallet. No XMR wallet or spend key is needed on the server.
  - Unswapped XMR is refunded to the store's XMR refund address, which is checked as a mainnet Monero address.
  - While the swap runs, the invoice shows as Processing through a pending payment. The BTC that arrives replaces it once that BTC is confirmed. The pending payment stops counting if the order is refunded, goes overdue, or hasn't paid out within a day.
  - Orders, status changes and transaction ids go into the invoice log and the search terms.
  - Needs Pegasus Swap API keys.
- **Pay from another network (new):** the token checkout lets the customer switch to another network without leaving the page. A chain that can't pay offers the others.
- **Search for failed swaps (new):** a LI.FI swap reported as failed or refunded is now searchable by its transaction hash and paying wallet, unless LI.FI shows it was sent to another BTC address. It never counts as payment. Swaps checked before this version aren't backfilled.
- **Exact amounts from providers:** Pegasus Swap and NEAR Intents responses are parsed with numbers read as exact decimals. Newtonsoft's default read them as doubles, which can drop digits of an amount sent as a JSON number (XMR has 12 decimals).
- **Lighter test build:** the tests reference BTCPay and xUnit directly instead of BTCPay's whole test project.
- **Cleanup:** removed two unused services from the checkout endpoint.
- **Releases:** tagged releases are built, tested and published by GitHub Actions. CI runs the tests on every pull request.

## 0.10.2 and earlier

See the git history.
