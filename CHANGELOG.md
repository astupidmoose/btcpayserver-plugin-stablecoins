# Changelog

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
