using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TriagePlus.App.Collection;
using TriagePlus.App.Windows;
using TriagePlus.Core;
using TriagePlus.Core.Reporting;

namespace TriagePlus.App.Collectors;

internal sealed partial class NetworkCollector : Collector
{
    public override string Id => "network";

    public override string Title => "Network";

    public override string Summary => "Adapters, IPs, Wi-Fi signal and drop-outs, internet/DNS tests, proxy, hosts file";

    public override async Task CollectAsync(CollectorContext ctx)
    {
        var s = ctx.Section;
        var gateways = new List<IPAddress>();
        var hasConnectedAdapter = false;

        ctx.Try("Adapters", () =>
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) && !IsNoise(n))
                .OrderByDescending(n => n.OperationalStatus == OperationalStatus.Up)
                .ThenBy(n => n.Name)
                .ToList();

            s.Heading("Network adapters");
            s.Table(
                ["Name", "Adapter", "Type", "Status", "Speed", "MAC", "IPv4", "Gateway", "DNS servers", "DHCP"],
                adapters.Select(n =>
                {
                    IPInterfaceProperties? ip = null;
                    try
                    {
                        ip = n.GetIPProperties();
                    }
                    catch (NetworkInformationException)
                    {
                    }

                    var v4 = ip?.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => $"{a.Address}/{a.PrefixLength}") ?? [];
                    var gw = ip?.GatewayAddresses.Select(g => g.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any)).ToList() ?? [];
                    if (n.OperationalStatus == OperationalStatus.Up)
                    {
                        gateways.AddRange(gw);
                        hasConnectedAdapter |= gw.Count > 0;
                    }

                    bool? dhcp = null;
                    try
                    {
                        dhcp = ip?.GetIPv4Properties()?.IsDhcpEnabled;
                    }
                    catch (NetworkInformationException)
                    {
                    }

                    return new object?[]
                    {
                        n.Name, n.Description, n.NetworkInterfaceType, n.OperationalStatus,
                        n.Speed > 0 && n.OperationalStatus == OperationalStatus.Up ? Speed(n.Speed) : null,
                        Mac(n.GetPhysicalAddress()),
                        n.OperationalStatus == OperationalStatus.Up ? v4 : null,
                        gw,
                        n.OperationalStatus == OperationalStatus.Up ? ip?.DnsAddresses.Select(d => d.ToString()) : null,
                        dhcp,
                    };
                }));

            foreach (var n in adapters.Where(n => n.OperationalStatus == OperationalStatus.Up))
            {
                try
                {
                    if (n.GetIPProperties().UnicastAddresses.Any(a => a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)))
                    {
                        ctx.Finding(Severity.Warning, "Network", $"{n.Name} has a self-assigned 169.254 address",
                            "It is connected but didn't get an address from the router (DHCP failed).");
                    }
                }
                catch (NetworkInformationException)
                {
                }
            }
        });

        await ctx.TryAsync("Connectivity tests", async () => await ConnectivityAsync(ctx, gateways.Distinct().ToList(), hasConnectedAdapter));

        await ctx.TryAsync("Wi-Fi", async () =>
        {
            var wlan = await ctx.RunAsync("netsh.exe", "wlan show interfaces", TimeSpan.FromSeconds(20));
            if (wlan.Output.Contains("location permission", StringComparison.OrdinalIgnoreCase))
            {
                s.Note("Wi-Fi details: Windows 11 only shares them when Location is on (Settings > Privacy & security > Location).");
            }
            else if (wlan.Output.Contains("SSID", StringComparison.OrdinalIgnoreCase) || wlan.Output.Contains("Signal", StringComparison.OrdinalIgnoreCase))
            {
                s.Heading("Wi-Fi");
                s.Code(wlan.Output, 40);
                if (Signal().Match(wlan.Output) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var signal) && signal < 50)
                {
                    ctx.Finding(Severity.Info, "Network", $"Weak Wi-Fi signal ({signal}%)", "Expect slow or dropping connections at this spot.");
                }
            }

            var drivers = await ctx.RunAsync("netsh.exe", "wlan show drivers", TimeSpan.FromSeconds(20));
            ctx.WriteRaw("wlan-drivers.txt", drivers.Output);
        });

        ctx.Try("Wi-Fi drop-outs", () =>
        {
            const string log = "Microsoft-Windows-WLAN-AutoConfig/Operational";
            if (!EventLogs.Exists(log))
            {
                return;
            }

            var events = EventLogs.Read(log, $"*[System[(EventID=8003 or EventID=8002 or EventID=11010) and {EventLogs.Within(ctx.Options.EventDays)}]]", 500, ctx.Token, data: true);
            var drops = events.Where(e => e.EventId == 8003).ToList();
            var failures = events.Where(e => e.EventId == 8002).ToList();
            if (events.Count == 0)
            {
                return;
            }

            s.Heading($"Wi-Fi connection history ({ctx.Options.EventDays} days)");
            s.Fields(("Disconnects", drops.Count), ("Failed connection attempts", failures.Count));
            s.Table(
                ["Time", "Event", "Network", "Reason"],
                events.Where(e => e.EventId != 11010).Select(e => new object?[]
                {
                    e.Time,
                    e.EventId == 8003 ? "Disconnected" : "Failed to connect",
                    e.Data.GetValueOrDefault("SSID") ?? e.Data.GetValueOrDefault("ProfileName"),
                    Format.OneLine(e.Data.GetValueOrDefault("Reason") ?? e.Data.GetValueOrDefault("FailureReason") ?? e.Message, 160),
                }),
                maxRows: 20);

            var perDay = drops.Count / (double)Math.Max(1, ctx.Options.EventDays);
            if (perDay >= 3 || failures.Count >= 10)
            {
                ctx.Finding(Severity.Info, "Network", "Wi-Fi drops often",
                    $"{drops.Count} disconnects and {failures.Count} failed connections in {ctx.Options.EventDays} days. Some disconnects are normal (sleep, shutdown), so check the reasons and times.");
            }
        });

        await ctx.TryAsync("Proxy", async () =>
        {
            const string ie = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
            var enabled = Native.RegistryNumber(ie, "ProxyEnable", RegistryHive.CurrentUser) == 1;
            var server = Native.Registry(ie, "ProxyServer", RegistryHive.CurrentUser) as string;
            var pac = Native.Registry(ie, "AutoConfigURL", RegistryHive.CurrentUser) as string;
            var winhttp = await ctx.RunAsync("netsh.exe", "winhttp show proxy", TimeSpan.FromSeconds(15));

            s.Heading("Proxy and hosts file");
            s.Fields(
                ("User proxy", enabled ? server ?? "On (no server set)" : "Off"),
                ("Proxy script (PAC)", pac),
                ("System (WinHTTP) proxy", winhttp.Output.Contains("Direct access", StringComparison.OrdinalIgnoreCase) ? "Direct access (none)" : Format.OneLine(winhttp.Output, 200)));

            if (enabled || !string.IsNullOrWhiteSpace(pac))
            {
                ctx.Finding(Severity.Info, "Network", "A proxy is configured", $"{(enabled ? server : null)} {pac}".Trim() + ". Unexpected proxies can come from adware.");
            }
        });

        ctx.Try("Hosts file", () =>
        {
            var path = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
            if (!File.Exists(path))
            {
                return;
            }

            var entries = File.ReadAllLines(path)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .ToList();
            s.Fields(("Hosts file entries", entries.Count == 0 ? "None (default)" : entries.Count.ToString()));
            if (entries.Count > 0)
            {
                s.Code(string.Join('\n', entries), 30);
                ctx.Finding(Severity.Info, "Network", $"Hosts file has {entries.Count} custom entr{(entries.Count == 1 ? "y" : "ies")}",
                    "These override DNS. Fine if deliberate (ad blocking, dev work); suspicious if they redirect common sites.");
            }
        });

        await ctx.TryAsync("ipconfig", async () =>
        {
            var ipconfig = await ctx.RunAsync("ipconfig.exe", "/all", TimeSpan.FromSeconds(20));
            ctx.WriteRaw("ipconfig-all.txt", ipconfig.Output);
            var routes = await ctx.RunAsync("route.exe", "print", TimeSpan.FromSeconds(20));
            ctx.WriteRaw("route-print.txt", routes.Output);
        });
    }

    private static async Task ConnectivityAsync(CollectorContext ctx, List<IPAddress> gateways, bool hasConnectedAdapter)
    {
        var rows = new List<object?[]>();

        async Task<(bool Ok, int Lost, string Result)> PingAsync(IPAddress address)
        {
            using var ping = new Ping();
            var times = new List<long>();
            for (var i = 0; i < 4; i++)
            {
                try
                {
                    var reply = await ping.SendPingAsync(address, 1500);
                    if (reply.Status == IPStatus.Success)
                    {
                        times.Add(reply.RoundtripTime);
                    }
                }
                catch (PingException)
                {
                }
            }

            var lost = 4 - times.Count;
            return times.Count == 0
                ? (false, lost, "No reply")
                : (true, lost, $"{times.Average():0} ms average, {lost} of 4 lost");
        }

        var gatewayOk = false;
        foreach (var gw in gateways)
        {
            var (ok, lost, result) = await PingAsync(gw);
            gatewayOk |= ok;
            rows.Add(["Ping router", gw.ToString(), result]);
            if (ok && lost > 0)
            {
                ctx.Finding(Severity.Info, "Network", "Packet loss to the router", $"{gw}: {result}.");
            }
        }

        var internetOk = false;
        foreach (var target in new[] { "1.1.1.1", "8.8.8.8" })
        {
            var (ok, _, result) = await PingAsync(IPAddress.Parse(target));
            internetOk |= ok;
            rows.Add(["Ping internet", target, result]);
        }

        var dnsOk = false;
        foreach (var host in new[] { "www.msftconnecttest.com", "www.google.com" })
        {
            var timer = Stopwatch.StartNew();
            try
            {
                var lookup = Dns.GetHostAddressesAsync(host, ctx.Token);
                if (await Task.WhenAny(lookup, Task.Delay(5000, ctx.Token)) == lookup)
                {
                    var addresses = await lookup;
                    dnsOk |= addresses.Length > 0;
                    rows.Add(["DNS lookup", host, $"{addresses.FirstOrDefault()} in {timer.ElapsedMilliseconds} ms"]);
                }
                else
                {
                    rows.Add(["DNS lookup", host, "Timed out"]);
                }
            }
            catch (SocketException ex)
            {
                rows.Add(["DNS lookup", host, $"Failed: {ex.SocketErrorCode}"]);
            }
        }

        bool? httpOk = null;
        bool? httpsOk = null;
        DateTimeOffset? serverTime = null;
        using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("TriagePlus/" + ReportRunner.Version);
            try
            {
                var timer = Stopwatch.StartNew();
                var body = await http.GetStringAsync("http://www.msftconnecttest.com/connecttest.txt", ctx.Token);
                httpOk = body.Trim() == "Microsoft Connect Test";
                rows.Add(["Internet check (HTTP)", "msftconnecttest.com", httpOk == true ? $"OK in {timer.ElapsedMilliseconds} ms" : $"Unexpected reply: {Format.OneLine(body, 80)}"]);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                httpOk = false;
                rows.Add(["Internet check (HTTP)", "msftconnecttest.com", $"Failed: {Format.OneLine(ex.Message, 120)}"]);
            }

            // Two well-known HTTPS endpoints that answer quickly; HTTPS only counts as broken if both fail.
            foreach (var (name, url) in new[] { ("www.google.com", "https://www.google.com/generate_204"), ("www.cloudflare.com", "https://www.cloudflare.com/cdn-cgi/trace") })
            {
                try
                {
                    var timer = Stopwatch.StartNew();
                    using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ctx.Token);
                    httpsOk = true;
                    serverTime ??= response.Headers.Date;
                    rows.Add(["Secure web (HTTPS)", name, $"HTTP {(int)response.StatusCode} in {timer.ElapsedMilliseconds} ms"]);
                }
                catch (TaskCanceledException) when (!ctx.Token.IsCancellationRequested)
                {
                    httpsOk ??= false;
                    rows.Add(["Secure web (HTTPS)", name, $"Timed out after {http.Timeout.TotalSeconds:0} s"]);
                }
                catch (HttpRequestException ex)
                {
                    httpsOk ??= false;
                    rows.Add(["Secure web (HTTPS)", name, $"Failed: {Format.OneLine(ex.InnerException?.Message ?? ex.Message, 160)}"]);
                }
            }
        }

        ctx.Section.Heading("Connectivity tests");
        ctx.Section.Table(["Test", "Target", "Result"], rows);

        if (serverTime is { } server)
        {
            var skew = DateTimeOffset.Now - server;
            ctx.Section.Fields(("PC clock vs internet time", $"{(skew >= TimeSpan.Zero ? "ahead by" : "behind by")} {Format.Duration(skew)}"));
            if (Math.Abs(skew.TotalMinutes) >= 5)
            {
                ctx.Finding(Severity.Warning, "Network", "PC clock is wrong", $"Off by {Format.Duration(skew)}. This breaks secure websites, sign-ins and activation. Check the CMOS battery and time sync.");
            }
        }

        // Plenty of routers ignore ping, so only mention it when the internet is down too.
        if (gateways.Count > 0 && !gatewayOk && httpOk != true && httpsOk != true)
        {
            ctx.Finding(Severity.Warning, "Network", "Can't reach the router", "The router didn't answer pings (some block ping, so check the internet tests too).");
        }

        if (!internetOk && !dnsOk && httpOk != true)
        {
            ctx.Finding(Severity.Warning, "Network", "No internet connection", hasConnectedAdapter ? "Connected to a network but nothing on the internet answered." : "No connected network adapter with a router.");
        }
        else if (internetOk && !dnsOk)
        {
            ctx.Finding(Severity.Warning, "Network", "DNS isn't working", "Internet addresses answer pings but names don't resolve. Check DNS settings, the router or security software.");
        }
        else if (httpOk == false && dnsOk)
        {
            ctx.Finding(Severity.Info, "Network", "Internet check failed", "Microsoft's connectivity test didn't return the expected reply: a captive portal, proxy or filter is in the way.");
        }

        if (httpOk == true && httpsOk == false)
        {
            ctx.Finding(Severity.Warning, "Network", "Secure (HTTPS) connections fail", "Plain HTTP works but HTTPS doesn't. Usually the clock, a proxy, or security software intercepting traffic.");
        }
    }

    /// <summary>Filter drivers, WAN miniports and other pseudo-adapters that show up as interfaces but aren't real connections.</summary>
    private static bool IsNoise(NetworkInterface n)
    {
        var text = $"{n.Name} {n.Description}";
        return System.Text.RegularExpressions.Regex.IsMatch(n.Name, @"-\d{4}$")
            || text.Contains("WAN Miniport", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Kernel Debug", StringComparison.OrdinalIgnoreCase)
            || text.Contains("RAS Async", StringComparison.OrdinalIgnoreCase)
            || n.OperationalStatus == OperationalStatus.NotPresent
            || (text.Contains("Wi-Fi Direct Virtual", StringComparison.OrdinalIgnoreCase) && n.OperationalStatus != OperationalStatus.Up);
    }

    private static string Speed(long bitsPerSecond) => bitsPerSecond >= 1_000_000_000
        ? $"{bitsPerSecond / 1_000_000_000.0:0.#} Gbps"
        : $"{bitsPerSecond / 1_000_000.0:0} Mbps";

    private static string? Mac(PhysicalAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 0 ? null : string.Join(':', bytes.Select(b => b.ToString("X2")));
    }

    [GeneratedRegex(@"Signal\s*:\s*(\d+)\s*%")]
    private static partial Regex Signal();
}
