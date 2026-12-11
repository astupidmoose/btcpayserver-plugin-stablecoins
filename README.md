# Cross-Chain Payments for BTCPay Server

A BTCPay Server plugin that lets customers pay a normal BTC invoice from other chains.

Each source chain is its own BTCPay payment method, so any checkout that lists BTCPay's payment methods (BTCPay's own, or a store integration) can offer them as separate options ("Ethereum", "Base"...). Whatever the customer pays with, the invoice is priced in BTC and native BTC lands at a fresh address from the store's own BTC wallet. The plugin never holds anyone's coins or keys.

| Route | Chains | How the customer pays |
|---|---|---|
| **LI.FI** (tokens from a wallet) | Ethereum, Base, Arbitrum, Optimism, Polygon, BNB Chain, Avalanche, Solana, Tron | Connects their wallet in the [LI.FI](https://li.fi) panel, picks any token, signs once. A bridge delivers BTC. |
| **NEAR Intents** (USDC, USDT from an exchange) | On each token checkout's own chain, where NEAR Intents takes the coin: USDC on Ethereum, Base, Arbitrum, Polygon, Solana, BNB Smart Chain, Avalanche, Optimism; USDT on Ethereum, Tron, BNB Smart Chain, Solana, Polygon, Arbitrum, Avalanche | Not a payment method of its own: "Send USDC from an exchange" buttons under the LI.FI panel. The customer sends an exact amount on that chain to a one-time deposit address from the [1Click API](https://github.com/defuse-protocol/one-click-sdk-typescript) (an exact-output quote for the BTC due, to the invoice's address). NEAR Intents holds the deposit until its solvers swap it; anything it cannot swap, and any excess, goes to the store's refund address for that network. Needs a 1Click API key. |
| **Pegasus Swap** (Monero) | Monero | Its own payment method (`PEGASUS_MONERO`), shown as a normal Monero invoice: an XMR amount, a QR code and a one-time address. Behind it, each invoice gets a fixed-rate [Pegasus Swap](https://pegasusswap.com/api-docs) order that pays the BTC due to the invoice's address. Pegasus Swap holds the XMR until the swap runs; XMR it cannot swap goes to the store's XMR refund address. Needs Pegasus Swap partner API keys. |

## What it adds

| Piece | Where |
|---|---|
| Chain catalog: payment method ids (`LIFI_ETHEREUM`...), LI.FI chain ids, the exchange options | `Swap/SwapSourceChain.cs` |
| Payment method: priced in BTC, reserves an address from the store's BTC wallet | `Swap/SwapToBtcPaymentMethodHandler.cs` |
| Listener: credits BTC delivered to those addresses, tracks confirmations | `Swap/SwapToBtcListener.cs` |
| Checkout: BTCPay's own checkout with the LI.FI panel, or the exchange deposit address | `Swap/SwapToBtcCheckout.cs`, `Views/Stablecoins/SwapCheckout.cshtml` |
| NEAR Intents deposits: quote, follow the deposit | `Intents/` |
| Pegasus Swap orders and the Monero checkout | `Pegasus/`, `Views/Stablecoins/MoneroCheckout.cshtml` |
| Checkout endpoints: exchange option, customer transaction reporting | `Controllers/UISwapCheckoutController.cs` |
| Wallet payment panel (LI.FI SDK), one bundle per wallet family (EVM, Solana, Tron) | `client/` → `Resources/js/swappanel-*.js` |
| Store settings page (Wallets → Other Chains), with an on/off switch for the whole feature | `Controllers/UISwapStoreController.cs`, `Views/Stablecoins/SwapSettings.cshtml` |
| Swap payments on the invoice page | `Views/Stablecoins/ViewSwapToBtcPaymentData.cshtml` |

Payment method ids use underscores, not dashes: some store integrations send the id back with every `-` turned into `_`, and BTCPay only maps that back for its built-in coins.

## How a payment works

1. Picking a chain creates a BTCPay invoice with only that method. The handler prices it in BTC and reserves the next address from the store's BTC on-chain wallet, exactly like a plain Bitcoin invoice, and labels the address with the invoice in the wallet.
2. The checkout is BTCPay's own (store header, amount in the invoice's currency, timer, View Details).
   - **Wallet:** the customer connects a wallet, picks one of the tokens they hold on that chain, and sees one locked amount ("Pay 0.004124 ETH"): an exact-output quote for the BTC due, including every swap and bridge fee. BTC and the swap route are never shown.
     - Two quotes are asked for the same token: LI.FI's route and, through this server, NEAR Intents' exact-output quote. The panel shows and pays whichever asks for less of the token (LI.FI on a tie), so NEAR Intents is also the backup when LI.FI has no route (most tokens on Solana and Tron, for example).
     - A NEAR Intents payment looks the same and takes one signature: on Pay, the server makes a one-time deposit address for this invoice's BTC (saved on the invoice before the address is used), and the wallet sends the token there in a plain transfer. What NEAR Intents cannot swap, and any excess, is refunded to the **customer's own wallet**. If the deposit asks more than 0.5% above the amount shown, the customer sees the new amount before anything is sent.
     - Off with "Also price wallet payments with NEAR Intents" in the settings; uses the NEAR Intents API key when set.
   - **Another network:** "Pay from another network" switches the wallet panel to any other chain the store accepts, on the same invoice and into the same BTC address (useful when a chain has no route for the amount). The invoice log records the chain the customer actually paid from. It is locked once the wallet has been asked to pay.
   - **From an exchange:** the checkout looks like a normal coin invoice: amount in USDC or USDT, QR code, address. NEAR Intents' temporary minimums are respected: below a minimum it recently refused, the buttons are hidden for that chain.
   - **Monero:** when the invoice is created, the server asks Pegasus Swap for an estimate; an order outside its minimum or maximum does not offer Monero. When the checkout opens, it creates a fixed-rate order (XMR in, the BTC due out to the invoice's address, the store's XMR refund address) and shows its deposit address and XMR amount, with a `monero:` payment link in the QR code. If the order would pay less BTC than due, it asks once more with proportionally more XMR. The XMR asked is never less than what covers the BTC due (plus the buffer) at the market price less 3%: the lower of the invoice's own XMR rate and Pegasus Swap's public price list. With neither price, Monero is unavailable for that checkout, and an order asking less XMR than that is never shown. An overdue order is replaced by a new one the next time the checkout loads.
     Once Pegasus Swap reports it has the XMR, the plugin keeps the invoice open (an hour at a time, renewed while the swap runs, for at most a day), so it does not expire while the swap runs. Nothing counts as paid until the BTC itself arrives, so a payout smaller than the order promised leaves the invoice short, never paid in full. XMR that Pegasus Swap only reports after the invoice expired is logged as a warning; the BTC then shows as paid late. Pending payments recorded by 0.13.3 or earlier (a Processing payment for the order's BTC) are still retired once the BTC settles, or if the order is refunded, goes overdue or has not paid out within a day. An order that is held up (error, pause, stuck) is logged as a warning.
3. BTC arrives at the invoice address. BTCPay's NBXplorer connection already watches the store's wallet; the listener records the payment under the chain's payment method. BTCPay's own Bitcoin listener only credits `BTC-CHAIN` addresses, so nothing is counted twice. On every block the listener also rescans the wallet's coins, which catches anything that arrived while BTCPay was down.
4. Confirmations follow the store's speed policy, as for on-chain BTC. Partial payments, overpayments, expiry and paid-late work as BTCPay normally does, and the checkout re-quotes whatever is still due.

## When something goes wrong

- **Too little BTC arrives:** the invoice is partially paid and the checkout quotes the rest. If it expires that way, refund the partial amount with BTCPay's Refund button.
- **A LI.FI route fails:** the bridge returns the funds to the customer's wallet on the source chain.
- **A NEAR Intents wallet payment cannot be swapped** (sent too late, or too little): NEAR Intents refunds it to the wallet it came from. The invoice log has the deposit address, the customer's wallet, the quote and each status change; the deposit address, quote id, wallet and transactions are search terms.
- **An exchange deposit NEAR Intents cannot swap** (too little, too late): it goes to the store's refund address on that network; refund the customer from there.
- **A Monero payment Pegasus Swap cannot swap:** it goes to the store's XMR refund address; refund the customer from there. An order that is held up (error, pause, stuck) is logged as a warning; contact Pegasus Swap with the order number.
- **Swap BTC in the wallet but the invoice expired unpaid** (every swap invoice on BTCPay 2.5 with plugin 0.13.6 or older): open **Other Chains → Missed swap payments**. It lists the store's expired swap invoices (last 30 days, or since a date you pick) whose address received BTC the invoice does not show. **Fix** records the confirmed BTC on the invoice and, when that BTC covers the invoice, marks it settled, which tells your shop the order is paid. Partly paid invoices are left for you to decide. Only BTC with the store's required confirmations (at least one) is recorded, and every change is written in the invoice log. Store owners only.
- **Late BTC:** recorded as paid late, like late on-chain BTC. XMR that Pegasus Swap only reports after the invoice expired (even if it was sent just before) is recorded the same way, as soon as Pegasus reports it, with a warning in the invoice log: mark the invoice settled once the BTC arrives if the customer paid in time.

For support, the invoice log records:

- **Wallet payments:** what the customer's browser reports when they press pay (wallet address, token, amount) and each transaction they sign, marked "Customer-reported, unverified". The server then asks LI.FI about each transaction hash: once LI.FI's BTC payout for it is a transaction this invoice received (and, when LI.FI reports the amount, the exact output, since LI.FI can pay several swaps in one transaction), the log says so and the wallet address and transaction hashes are added to the invoice's search terms. A swap LI.FI reports as failed or refunded is logged as a warning, and its transaction hash and wallet address are still added to the search terms (unless LI.FI shows it was sent to another BTC address), so a customer asking about a refund can be found; it never counts as payment. A swap whose BTC never reaches the invoice is logged as a warning only. These checks are saved with the invoice and resume after a restart.
- **Exchange payments:** each NEAR Intents quote (deposit address, amount, deadline, refund address, quote id), its status changes, why a quote failed, the customer's deposit transaction and NEAR Intents' BTC payout transaction. Quotes are saved with the invoice and followed by the server until they settle, even after the customer closes the checkout or BTCPay restarts. The deposit address, quote id and transaction hashes are added to the search terms.
- **Monero payments:** each Pegasus Swap order (order number, deposit address, XMR amount, BTC amount, refund address), every status change, why an order failed, the customer's XMR deposit transaction and Pegasus Swap's BTC payout transaction. Orders are saved with the invoice and followed for up to a day, also after a restart. The order number, deposit address and transaction ids are added to the search terms.

Pasting whatever the customer sends you (their wallet, a transaction hash, the address they paid) into the Invoices search finds the invoice once the provider has confirmed it, or has reported that swap failed or refunded. An EVM wallet is found in lower case or checksummed. After an update, swaps checked by an earlier version are made searchable the same way, once, in the background. Unverified reports are in the invoice log only.

## Settings (per store)

- An Enable switch for the whole feature. Off removes every chain from every checkout but keeps your choices.
- Which chains are enabled, and USDC/USDT from an exchange.
- LI.FI: integrator name (from [portal.li.fi](https://portal.li.fi)), optional API key, integrator fee (default 0). LI.FI's key is sent to the customer's browser, as LI.FI requires, so only set one if you hit rate limits.
- WalletConnect project ID (optional): lets customers connect a mobile EVM wallet by scanning a QR code; browser wallets work without it. To get one, sign up free at [Reown](https://cloud.reown.com) (formerly WalletConnect Cloud), create a project, copy its Project ID into this field, and add your BTCPay domain (for example `btcpay.example.com`) to the project's allowed domains.
- NEAR Intents: 1Click API key, refund addresses (EVM, Solana, Tron), price tolerance (default 50 bps). The 1Click key stays on the server.
- Pegasus Swap: public and secret API keys, and an XMR refund address (checked as a Monero mainnet address). The keys stay on the server. If the store also has BTCPay's own Monero payment method, turn it off so customers see one Monero option.

The NEAR Intents key and the Pegasus Swap secret are saved encrypted with BTCPay's data-protection key ring, and are never shown again: the settings page only says a key is saved (leave the field empty to keep it, tick Remove to delete it). A database restored on another server cannot decrypt them, so enter them again there. The LI.FI key and the Pegasus Swap public key are not secret and are shown to people who can change the store settings. All keys are kept only in the plugin's own store setting, never in the payment method settings that BTCPay's API returns, and the API refuses a payment method config that carries one.
- Amount buffer: extra BTC asked from the customer (default 0). Leave it at 0 and set the store's payment tolerance to about 1% to absorb small shortfalls yourself.

Also set a longer invoice expiry (for example 60 minutes): swaps to BTC usually take several minutes.

## Privacy and third parties

On a checkout that offers these payment methods, the customer's browser talks to LI.FI (li.quest), the chain's public RPC endpoints, and, when a mobile wallet connects by QR code, WalletConnect/Reown relays. Wallet addresses and amounts are visible to them, as with any wallet payment. The BTCPay server talks to LI.FI (transaction status), NEAR Intents' 1Click API (quotes and status) and, for Monero, Pegasus Swap's API (estimates, orders and status, and its public price list). Nothing is sent anywhere else.

## Build, test, package

Requires the .NET 10 SDK and the BTCPay submodule (pinned to v2.5.0; the plugin also loads on 2.4.5):

```bash
git submodule update --init --recursive
dotnet build src/BTCPayServer.Plugins.Stablecoins/BTCPayServer.Plugins.Stablecoins.csproj
dotnet test --project tests/BTCPayServer.Plugins.Stablecoins.Tests/BTCPayServer.Plugins.Stablecoins.Tests.csproj
```

Releases: push a tag `vX.Y.Z` matching `<Version>` on a commit on `main` (or run the Release workflow on `main`). GitHub Actions tests, packages and publishes the `.btcpay` with its `SHA256SUMS`, using that version's CHANGELOG.md section as notes. CI runs the tests on every pull request.

The panel bundles are committed. To rebuild them: `cd client && npm ci && npm run build`. Dependencies are pinned to exact versions, and the build stops if `npm audit` reports a high-severity issue in a runtime dependency, apart from the ones `client/audit.mjs` accepts with its reason.

For local testing against fake servers, set `BTCPAY_STABLECOINS_ONECLICK_URL` (1Click) and `BTCPAY_STABLECOINS_PEGASUS_URL` (Pegasus Swap).

To make an installable package the same way the [Plugin Builder](https://plugin-builder.btcpayserver.org/) does:

```bash
dotnet publish src/BTCPayServer.Plugins.Stablecoins/BTCPayServer.Plugins.Stablecoins.csproj -c Release -o out/publish
dotnet run --project submodules/btcpayserver/BTCPayServer.PluginPacker -c Release -- out/publish BTCPayServer.Plugins.Stablecoins out/pack
```

Upload the resulting `.btcpay` file under Server Settings → Plugins → Upload. On the Plugin Builder, point a build at this repository with plugin directory `src/BTCPayServer.Plugins.Stablecoins`.

## Known limits

- **Not yet run end to end on mainnet.** LI.FI, NEAR Intents and Pegasus Swap are faked in the local tests.
- **Pegasus Swap** does not document its fees, how long a fixed rate holds, or which response field carries which amount when the BTC amount is given. The plugin reads the XMR amount from whichever side is not the BTC, and checks the order's BTC amount against what is due. Since a fixed-rate order has paid less than it stated, the XMR asked is also checked against the market price.
- **NEAR Intents minimums** change over time ($1,000 on BNB Smart Chain and $100 on Tron on 2026-10-16), which rules out small orders on those chains while they last.
- **Refunds** use BTCPay's own refund flow (BTC). Address screening is not built.

## Roadmap

- Publish on the Plugin Builder.
