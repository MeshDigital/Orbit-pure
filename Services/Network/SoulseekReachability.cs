using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace SLSKDONET.Services.Network;

public enum PeerReach { Unknown, Yes, No }

public enum RouterPortState { Off, Asking, Open, NoRouter, Refused }

/// <summary>
/// Whether other people on Soulseek can connect to this computer, judged from ORBIT's own traffic: no test site is asked.
/// Someone connecting from outside proves it. Someone who can't get in asks the server to have us connect to them
/// instead; when many people do that and nobody gets in, the port is closed to them.
/// </summary>
public sealed class SoulseekReachability
{
    /// <summary>
    /// This many different people without one getting in. Some programs always ask the server as well, but then they
    /// also connect directly, which clears the count.
    /// </summary>
    internal const int PeopleForNo = 30;

    // Soulseek.NET's own texts; SoulseekReachabilityTests runs the real library to notice a change.
    private const string CameIn = "Accepted incoming connection from ";
    private const string AskedUs = " ConnectToPeer request from ";

    private readonly object _gate = new();
    private readonly HashSet<string> _askedUs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised on any thread, after any of the values changed.</summary>
    public event Action? Changed;

    public PeerReach Reach { get; private set; }
    public RouterPortState Router { get; private set; }
    public int Port { get; private set; }

    /// <summary>Which addresses count as outside; replaced in tests, where everyone is on this computer.</summary>
    internal Func<IPAddress, bool> IsOutside { get; set; } = IsPublic;

    /// <summary>A new session or a new port: what was seen before says nothing about it.</summary>
    public void Reset(int port)
    {
        lock (_gate)
        {
            _askedUs.Clear();
            Port = port;
            Reach = PeerReach.Unknown;
        }
        Changed?.Invoke();
    }

    public void SetRouter(RouterPortState state)
    {
        lock (_gate)
        {
            if (Router == state) return;
            Router = state;
            // The port just opened, so "nobody gets in" has to be found out again.
            if (state == RouterPortState.Open && Reach == PeerReach.No)
            {
                Reach = PeerReach.Unknown;
                _askedUs.Clear();
            }
        }
        Changed?.Invoke();
    }

    /// <summary>One message from Soulseek.NET.</summary>
    public void Observe(string message)
    {
        lock (_gate)
        {
            var before = Reach;
            if (message.StartsWith(CameIn, StringComparison.Ordinal))
            {
                if (!IPAddress.TryParse(FirstWord(message, CameIn.Length), out var address) || !IsOutside(address)) return;
                _askedUs.Clear();
                Reach = PeerReach.Yes;
            }
            else if (message.StartsWith("Received ", StringComparison.Ordinal)
                && message.IndexOf(AskedUs, StringComparison.Ordinal) is var at and > 0)
            {
                // "… from {name} ({address})": a name can hold spaces and brackets, so cut at the last bracket.
                var name = message[(at + AskedUs.Length)..];
                var end = name.LastIndexOf(" (", StringComparison.Ordinal);
                if (_askedUs.Count < PeopleForNo) _askedUs.Add(end > 0 ? name[..end] : name);
                if (_askedUs.Count >= PeopleForNo) Reach = PeerReach.No;
            }
            if (Reach == before) return;
        }
        Changed?.Invoke();
    }

    /// <summary>For beside "Connected as …"; empty while it isn't known.</summary>
    public string ShortText => Reach switch
    {
        PeerReach.Yes => "Others can reach you",
        PeerReach.No => "Others can't reach you",
        _ => ""
    };

    /// <summary>For Settings: what is known and what to do about it.</summary>
    public string Explain(bool connected) => (connected, Reach, Router) switch
    {
        (false, _, _) => "Connect to Soulseek to find out.",
        (_, PeerReach.Yes, _) => "People can connect to you directly.",
        (_, PeerReach.No, RouterPortState.Open) =>
            "The port is open on your router, but nobody gets in. A firewall may block ORBIT, or your internet provider shares your address with other customers.",
        (_, PeerReach.No, _) =>
            $"Nobody gets in, so you can't trade with people who have the same problem. Let ORBIT open the port on your router, or forward TCP port {Port} to this computer yourself.",
        _ => "Not known yet. ORBIT finds out from its own traffic while you search and share."
    };

    /// <summary>For Settings, under the switch that opens the port.</summary>
    public string RouterText => Router switch
    {
        RouterPortState.Asking => "Asking your router…",
        RouterPortState.Open => $"Port {Port} is open on your router. ORBIT keeps it open while you're connected.",
        RouterPortState.NoRouter => "No router answered. Turn on UPnP in your router, or forward the port yourself. ORBIT keeps trying.",
        RouterPortState.Refused => "Your router didn't open the port. Another device may use it: try another port, or forward it yourself.",
        _ => "Uses UPnP, for as long as you're connected to Soulseek. Your router must allow it."
    };

    private static string FirstWord(string text, int start)
    {
        var end = text.IndexOf(' ', start);
        return end < 0 ? text[start..] : text[start..end];
    }

    /// <summary>False for this computer, the home network and a provider's shared range: those get in without an open port.</summary>
    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !address.IsIPv6UniqueLocal;
        var b = address.GetAddressBytes();
        return !(b[0] is 0 or 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] is >= 64 and <= 127));
    }
}
