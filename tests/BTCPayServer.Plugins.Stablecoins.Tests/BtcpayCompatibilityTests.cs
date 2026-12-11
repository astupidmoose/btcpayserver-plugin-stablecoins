using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using BTCPayServer.Plugins.Stablecoins.Swap;

namespace BTCPayServer.Plugins.Stablecoins.Tests;

/// <summary>
/// BTCPay 2.5 removed the includeOffchain argument of BTCPayWallet.GetTransactionAsync and of the GetTransactions
/// extension. The listener, built for 2.4.5, called both: on 2.5 every swap's BTC failed to record (the method no longer
/// existed), so the BTC reached the store's wallet but the invoice expired unpaid.
/// </summary>
public class BtcpayCompatibilityTests
{
    /// <summary>"Type::Member" for every member of another assembly that the plugin calls.</summary>
    static HashSet<string> ReferencedMembers()
    {
        using var stream = File.OpenRead(typeof(SwapToBtcListener).Assembly.Location);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        var members = new HashSet<string>();
        foreach (var handle in md.MemberReferences)
        {
            var member = md.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference)
                continue;
            var type = md.GetTypeReference((TypeReferenceHandle)member.Parent);
            members.Add($"{md.GetString(type.Namespace)}.{md.GetString(type.Name)}::{md.GetString(member.Name)}");
        }
        return members;
    }

    [Fact]
    public void TheListenerReadsTransactionsFromNBXplorerNotFromTheWalletLookupsBtcpay25Changed()
    {
        var members = ReferencedMembers();
        Assert.DoesNotContain("BTCPayServer.Services.Wallets.BTCPayWallet::GetTransactionAsync", members);
        Assert.DoesNotContain("BTCPayServer.Extensions::GetTransactions", members);
        Assert.Contains("NBXplorer.ExplorerClient::GetTransactionAsync", members);
    }

    [Fact]
    public void BtcThatCannotBeRecordedIsSaidOnceOnItsInvoice()
    {
        var reported = new ConcurrentDictionary<string, byte>();
        var missing = new MissingMethodException("Method not found");
        Assert.True(SwapToBtcListener.ShouldReport(reported, "inv-1", "aa-0", missing));
        // The sweep tries again on every block: not said again.
        Assert.False(SwapToBtcListener.ShouldReport(reported, "inv-1", "aa-0", missing));
        // Other BTC, another invoice or another failure is said.
        Assert.True(SwapToBtcListener.ShouldReport(reported, "inv-1", "bb-1", missing));
        Assert.True(SwapToBtcListener.ShouldReport(reported, "inv-2", "aa-0", missing));
        Assert.True(SwapToBtcListener.ShouldReport(reported, "inv-1", "aa-0", new TimeoutException()));

        var note = SwapToBtcListener.FailureNote("aa-0", missing);
        Assert.Contains("aa-0", note);
        Assert.Contains("MissingMethodException", note);
        Assert.Contains("store's wallet", note);
        // Points to the page that records the BTC, not to marking the invoice settled by hand, which leaves the payment off it.
        Assert.Contains("Missed swap payments", note);
    }
}
