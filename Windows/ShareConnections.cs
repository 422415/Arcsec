using System.Net;
using System.Net.Sockets;

namespace Arcsec;

internal sealed partial class ShareWindow
{
    private readonly Button startNearby = ButtonOf("Start pairing", primary: true);
    private readonly Button joinNearby = ButtonOf("Connect", primary: true);
    private readonly Label nearbyWait = LabelOf("", Muted);
    private readonly Label hostHint = LabelOf("", Muted);
    private readonly Label searchStatus = LabelOf("", Muted);
    private readonly ComboBox computers = new() { DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TableLayoutPanel nearbyPanel = Stack();
    private readonly TableLayoutPanel hostCompare = Stack();
    private readonly TableLayoutPanel viewerCompare = Stack();
    private readonly Label hostDigits = NumberLabel();
    private readonly Label viewerDigits = NumberLabel();
    private readonly Button confirmHost = ButtonOf("Match and share", primary: true);
    private readonly Button confirmViewer = ButtonOf("Match and connect", primary: true);
    private readonly Dictionary<IPAddress, long> lastSeen = new();
    private readonly System.Windows.Forms.Timer expireComputers = new() { Interval = 2000 };
    private CancellationTokenSource? discovery;
    private TaskCompletionSource<bool>? comparisonDecision;
    private bool hasHost, hasViewer;

    private void StopDiscovery()
    {
        expireComputers.Stop();
        discovery?.Cancel();
        discovery = null;
    }

    private async void AnswerDiscovery(LanInterface network)
    {
        using var session = new CancellationTokenSource();
        discovery = session;
        try { await NearbyComputers.RespondAsync(network, session.Token); }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (SocketException)
        {
            if (discovery == session) nearbyWait.Text = $"Discovery unavailable. Enter {network.Address} on the other PC within 2 minutes.";
        }
        finally { if (discovery == session) discovery = null; }
    }

    private async void UpdateDiscovery()
    {
        if (operation is not null || closing) return;
        StopDiscovery();
        if (tabs.SelectedIndex != 1 || hasHost) return;
        computers.Items.Clear();
        computers.Text = "";
        lastSeen.Clear();
        var network = LanInterface.Available().FirstOrDefault();
        if (network is null)
        {
            searchStatus.Text = "Connect both PCs to the same Wi-Fi or Ethernet network.";
            return;
        }
        searchStatus.Text = "Looking for PCs on this network… You can also enter an IP address.";
        using var session = new CancellationTokenSource();
        discovery = session;
        expireComputers.Start();
        try
        {
            await NearbyComputers.BrowseAsync(network, pc => {
                if (discovery != session) return;
                if (!lastSeen.ContainsKey(pc.Address))
                {
                    if (lastSeen.Count >= 32) return;
                    computers.Items.Add(pc);
                    if (computers.Text.Length == 0) computers.SelectedIndex = 0;
                    searchStatus.Text = "Check the number on both PCs before accepting.";
                }
                lastSeen[pc.Address] = Environment.TickCount64;
            }, session.Token);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (SocketException)
        {
            if (discovery == session) searchStatus.Text = "Discovery unavailable. Enter the IP address shown on the other PC.";
        }
        finally
        {
            if (discovery == session)
            {
                expireComputers.Stop();
                discovery = null;
            }
        }
    }

    private void ExpireComputers()
    {
        foreach (var pc in computers.Items.Cast<NearbyComputer>().ToArray())
        {
            if (Environment.TickCount64 - lastSeen[pc.Address] < 6500) continue;
            lastSeen.Remove(pc.Address);
            if (Equals(computers.SelectedItem, pc)) computers.Text = "";
            computers.Items.Remove(pc);
            if (computers.Items.Count == 0) searchStatus.Text = "No PCs found. Choose Start pairing on the other PC or enter its IP.";
        }
    }

    private Task JoinNearbyAsync()
    {
        if (computers.SelectedItem is NearbyComputer pc && pc.ToString() == computers.Text)
            return ViewAsync(remember: true, nearbyHost: pc.Address);
        try { return ViewAsync(remember: true, nearbyHost: LanAddress.Parse(computers.Text)); }
        catch (FormatException)
        {
            viewStatus.Text = "Choose a nearby PC or enter its private IP address.";
            computers.Focus();
            return Task.CompletedTask;
        }
    }

    private NearbyPairing? ViewerComparison(IPAddress host)
    {
        var networks = LanInterface.Available();
        var local = networks.Where(n => n.Contains(host)).MaxBy(n => n.PrefixLength);
        if (local is null || networks.Any(n => n.Address.Equals(host)))
        {
            viewStatus.Text = "Choose a different PC on this network. For another network, use an invitation code.";
            return null;
        }
        return new NearbyPairing(local.PrefixLength, (peer, digits, token) => ConfirmNumbersAsync(peer, digits, host: false, token));
    }

    private async Task<bool> ConfirmNumbersAsync(IPAddress peer, string digits, bool host, CancellationToken token)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await InvokeAsync(() => {
            token.ThrowIfCancellationRequested();
            StopDiscovery();
            comparisonDecision = decision;
            nearbyWait.Visible = false;
            (host ? hostDigits : viewerDigits).Text = digits;
            (host ? hostCompare : viewerCompare).Visible = true;
            if (tray.Visible)
                tray.ShowBalloonTip(10000, "Arcsec pairing request", "Open Arcsec to compare the numbers.", ToolTipIcon.Info);
            (host ? confirmHost : confirmViewer).Enabled = true;
            (host ? hostStatus : viewStatus).Text = host
                ? $"Request from {peer} to view {SharedScreen}."
                : $"Pairing with {peer}";
        }, token);
        return await decision.Task.WaitAsync(token);
    }

    private void BuildComparison(bool host)
    {
        var confirm = host ? confirmHost : confirmViewer;
        var reject = ButtonOf("Cancel pairing");
        confirm.Click += (_, _) => {
            if (comparisonDecision?.TrySetResult(true) != true) return;
            confirm.Enabled = false;
            (host ? hostStatus : viewStatus).Text = "Waiting for the other PC to confirm…";
        };
        reject.Click += (_, _) => {
            if (comparisonDecision?.TrySetResult(false) != true) StopSession();
        };
        FillCard(host ? hostCompare : viewerCompare, Heading("Do the numbers match?"),
            LabelOf("Compare all eight digits on both screens. Cancel if they differ.", Muted),
            host ? hostDigits : viewerDigits,
            LabelOf(host ? "This saves the device. Check the automatic viewing and keyboard and mouse settings below before sharing." :
                "This saves the other PC so you can reconnect without a code.", Muted),
            Row(confirm, reject));
    }
}
