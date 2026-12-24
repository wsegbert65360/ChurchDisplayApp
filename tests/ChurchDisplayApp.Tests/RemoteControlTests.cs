using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Threading;
using ChurchDisplayApp.Interfaces;
using ChurchDisplayApp.Models;
using ChurchDisplayApp.Services;
using Xunit;

namespace ChurchDisplayApp.Tests;

/// <summary>Phase 4 task 15: what the phone is told for each play outcome.</summary>
public class RemoteResponseTests
{
    [Theory]
    [InlineData(RemotePlayResult.Started, 200)]
    [InlineData(RemotePlayResult.StalePlaylist, 409)]
    [InlineData(RemotePlayResult.NotFound, 404)]
    [InlineData(RemotePlayResult.FileMissing, 422)]
    [InlineData(RemotePlayResult.Failed, 422)]
    [InlineData(RemotePlayResult.NotReady, 503)]
    public void Each_outcome_has_its_own_status(RemotePlayResult result, int expected) =>
        Assert.Equal(expected, RemoteResponses.ForPlay(new RemotePlayOutcome(result)).StatusCode);

    [Fact]
    public void Failures_always_carry_a_message_the_phone_can_show()
    {
        foreach (var result in Enum.GetValues<RemotePlayResult>().Where(r => r != RemotePlayResult.Started))
        {
            var json = JsonSerializer.Serialize(RemoteResponses.ForPlay(new RemotePlayOutcome(result)).Body);
            using var doc = JsonDocument.Parse(json);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("message").GetString()));
        }
    }

    [Fact]
    public void The_specific_reason_is_passed_through()
    {
        var body = JsonSerializer.Serialize(RemoteResponses.ForPlay(
            new RemotePlayOutcome(RemotePlayResult.FileMissing, "'hymn.mp3' is missing or its drive is disconnected.")).Body);
        Assert.Contains("hymn.mp3", body);
        Assert.Contains("file-missing", body);
    }
}

/// <summary>Phase 4 task 16: the last intended volume wins.</summary>
public class VolumeSequenceGateTests
{
    [Fact]
    public void In_order_requests_are_all_applied()
    {
        var gate = new VolumeSequenceGate();
        for (var s = 1; s <= 20; s++)
            Assert.True(gate.TryAccept("phone", s));
    }

    [Fact]
    public void A_late_older_request_is_dropped_on_a_slow_connection()
    {
        var gate = new VolumeSequenceGate();
        Assert.True(gate.TryAccept("phone", 5));   // 30% (newest) arrives first
        Assert.False(gate.TryAccept("phone", 4));  // 80% (older) arrives late: ignored
        Assert.False(gate.TryAccept("phone", 5));  // a duplicate is ignored too
        Assert.True(gate.TryAccept("phone", 6));
    }

    [Fact]
    public void Phones_are_independent_and_unnumbered_requests_always_apply()
    {
        var gate = new VolumeSequenceGate();
        Assert.True(gate.TryAccept("a", 10));
        Assert.True(gate.TryAccept("b", 1));
        Assert.True(gate.TryAccept(null, null));
        Assert.True(gate.TryAccept("a", null));
    }

    [Fact]
    public void Many_page_reloads_do_not_grow_without_limit()
    {
        var gate = new VolumeSequenceGate();
        for (var i = 0; i < 500; i++)
            Assert.True(gate.TryAccept("page" + i, 1));
        Assert.True(gate.TryAccept("page499", 2));
        Assert.False(gate.TryAccept("page499", 1));
    }
}

/// <summary>Phase 4 task 18: the QR code points at an address a phone can reach.</summary>
public class NetworkAddressRankerTests
{
    private static AdapterAddress A(string ip, string name, NetworkInterfaceType type, bool gateway, string? description = null) =>
        new(ip, name, description ?? name, type, gateway);

    [Fact]
    public void Physical_wifi_with_a_router_beats_a_hyper_v_switch_listed_first()
    {
        var ranked = NetworkAddressRanker.Rank(new[]
        {
            A("172.24.16.1", "vEthernet (Default Switch)", NetworkInterfaceType.Ethernet, false, "Hyper-V Virtual Ethernet Adapter"),
            A("192.168.1.42", "Wi-Fi", NetworkInterfaceType.Wireless80211, true, "Intel Wi-Fi 6 AX201"),
        });
        Assert.Equal("192.168.1.42", ranked[0].Address);
    }

    [Fact]
    public void Ethernet_and_wifi_are_both_offered_vpn_and_virtual_are_not()
    {
        var ranked = NetworkAddressRanker.Rank(new[]
        {
            A("10.8.0.5", "WireGuard Tunnel", NetworkInterfaceType.Unknown, false),
            A("192.168.1.42", "Wi-Fi", NetworkInterfaceType.Wireless80211, true),
            A("192.168.0.10", "Ethernet", NetworkInterfaceType.Ethernet, true, "Realtek PCIe GbE"),
            A("192.168.56.1", "VirtualBox Host-Only Network", NetworkInterfaceType.Ethernet, false),
        });
        var choices = NetworkAddressRanker.PlausibleChoices(ranked).Select(a => a.Address).ToList();

        Assert.Equal(2, choices.Count);
        Assert.Contains("192.168.1.42", choices);
        Assert.Contains("192.168.0.10", choices);
        // Both physical adapters rank above both virtual ones.
        var order = ranked.Select(a => a.Address).ToList();
        Assert.True(Math.Max(order.IndexOf("192.168.1.42"), order.IndexOf("192.168.0.10"))
            < Math.Min(order.IndexOf("10.8.0.5"), order.IndexOf("192.168.56.1")));
    }

    [Fact]
    public void Link_local_and_loopback_are_never_offered()
    {
        var ranked = NetworkAddressRanker.Rank(new[]
        {
            A("169.254.10.3", "Ethernet 2", NetworkInterfaceType.Ethernet, false),
            A("127.0.0.1", "Loopback", NetworkInterfaceType.Loopback, false),
        });
        Assert.Empty(ranked);
    }

    [Fact]
    public void With_only_a_virtual_adapter_it_is_still_offered_rather_than_nothing()
    {
        var ranked = NetworkAddressRanker.Rank(new[] { A("172.24.16.1", "vEthernet (WSL)", NetworkInterfaceType.Ethernet, false) });
        Assert.Single(NetworkAddressRanker.PlausibleChoices(ranked));
    }
}

/// <summary>
/// Phase 4 tasks 15, 16 and 19 through the real HTTP server, with a fake controller, on a free local port.
/// </summary>
public sealed class RemoteServerHttpTests : IAsyncLifetime
{
    private sealed class FakeController : IDisplayController
    {
        public RemotePlayOutcome PlayIndexOutcome = RemotePlayOutcome.Started;
        public RemotePlayOutcome PlayOutcome = RemotePlayOutcome.Started;
        public readonly List<double> Volumes = new();
        public int Blanks;
        public void Next() { }
        public void Previous() { }
        public RemotePlayOutcome Play() => PlayOutcome;
        public void Pause() { }
        public void Stop() { }
        public void Blank() => Blanks++;
        public void SetVolume(double volume) => Volumes.Add(volume);
        public void VolumeUp() { }
        public void VolumeDown() { }
        public RemotePlayOutcome PlayIndex(int index, int? expectedPlaylistVersion = null) => PlayIndexOutcome;
        public RemoteStatus GetStatus() => new("Idle", 0, "00:00", "00:00", 0.5);
        public RemotePlaylist GetPlaylist() => new(1, Array.Empty<RemotePlaylistItem>());
        public void Amen() { }
    }

    private readonly FakeController _controller = new();
    private readonly RemoteControlServer _server = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private Dispatcher _dispatcher = null!;
    private string _base = "";

    public async Task InitializeAsync()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        _dispatcher = await ready.Task;

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        await _server.StartAsync(_dispatcher, _controller, port);
        _base = $"http://127.0.0.1:{port}";
    }

    public async Task DisposeAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _server.StopAsync(cts.Token);
        _dispatcher.InvokeShutdown();
        _http.Dispose();
    }

    private async Task<(int Status, JsonElement Body)> Post(string path)
    {
        using var response = await _http.PostAsync(_base + path, null);
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(text) ? "{}" : text);
        return ((int)response.StatusCode, doc.RootElement.Clone());
    }

    private Task Flush() => _dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task;

    [Fact]
    public async Task Missing_file_is_reported_to_the_phone_with_the_reason()
    {
        _controller.PlayIndexOutcome = new RemotePlayOutcome(RemotePlayResult.FileMissing, "'prelude.mp4' is missing or its drive is disconnected.");

        var (status, body) = await Post("/api/play/2?v=1");

        Assert.Equal(422, status);
        Assert.Equal("file-missing", body.GetProperty("reason").GetString());
        Assert.Contains("prelude.mp4", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Play_reports_a_real_failure_instead_of_ok()
    {
        _controller.PlayOutcome = new RemotePlayOutcome(RemotePlayResult.Failed, "Couldn't start 'x.mp4'.");
        var (status, body) = await Post("/api/play");
        Assert.Equal(422, status);
        Assert.Equal("Couldn't start 'x.mp4'.", body.GetProperty("message").GetString());

        _controller.PlayOutcome = RemotePlayOutcome.Started;
        Assert.Equal(200, (await Post("/api/play")).Status);
    }

    [Fact]
    public async Task Stale_playlist_is_still_rejected()
    {
        _controller.PlayIndexOutcome = new RemotePlayOutcome(RemotePlayResult.StalePlaylist);
        Assert.Equal(409, (await Post("/api/play/0?v=99")).Status);
    }

    [Fact]
    public async Task Late_older_volume_request_does_not_override_the_newer_one()
    {
        Assert.Equal(200, (await Post("/api/volume/0.30?c=phone1&s=2")).Status); // newest arrives first
        var late = await Post("/api/volume/0.80?c=phone1&s=1");                  // older one arrives late
        Assert.True(late.Body.GetProperty("ignored").GetBoolean());
        await Post("/api/volume/0.55"); // an old page without numbers still works
        await Flush();

        Assert.Equal(new[] { 0.30, 0.55 }, _controller.Volumes);
    }

    [Fact]
    public async Task Blank_route_reaches_the_controller()
    {
        Assert.Equal(200, (await Post("/api/blank")).Status);
        await Flush();
        Assert.Equal(1, _controller.Blanks);
    }
}
