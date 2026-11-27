using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine.Networking;

/// <summary>
/// The certificate pin of a phone (PHONE_CLOUD_JOBS.md §9.7, §9.9): the leaf certificate's DER SubjectPublicKeyInfo, SHA-256, compared
/// in constant time with the pin. Attached to every UnityWebRequest to a phone (health, API, blobs). Without a pin (null) it accepts any
/// certificate and only records its key: the trust-on-first-use probe of a typed address at pairing, confirmed by the key check digits.
/// Unity may call it off the main thread: it only hashes and compares.
/// </summary>
public sealed class PinnedCertHandler : CertificateHandler
{
    readonly string pin;
    volatile string seen;

    public PinnedCertHandler(string pinHex) => pin = pinHex;

    /// <summary>the SPKI SHA-256 of the certificate the server showed (null before the handshake, or not a certificate)</summary>
    public string SeenSpki => seen;

    protected override bool ValidateCertificate(byte[] certificateData)
    {
        string h = ClassSyncCore.SpkiSha256Hex(certificateData);
        if (seen == null && h != null) seen = h;
        if (h == null) return false;
        return pin == null || ClassSyncCore.PinMatches(pin, h);
    }

    /// <summary>a pinned handler for a phone endpoint, none (the platform's normal TLS checks) for a PC url</summary>
    public static void Attach(UnityWebRequest r, ClassSyncEndpoint ep)
    {
        if (ep != null && ep.Pinned) r.certificateHandler = new PinnedCertHandler(ep.Spki);
    }
}

/// <summary>
/// UDP discovery of phones on port 8801 (§9.8): a pair? or where? probe to 255.255.255.255 and each subnet broadcast, then the phones'
/// unicast here replies for a while. Blocking: call it from a worker thread (Task.Run), never the main thread.
/// </summary>
public static class PhoneDiscovery
{
    public sealed class Found
    {
        public DiscoveryReply Reply;
        public string From;
        public List<string> Urls => Reply.CandidateUrls(From);
    }

    public static List<Found> Probe(string probeJson, int listenMs, CancellationToken cancel = default)
    {
        List<Found> found = new();
        using UdpClient udp = new(new IPEndPoint(IPAddress.Any, 0));
        udp.EnableBroadcast = true;
        byte[] msg = Encoding.UTF8.GetBytes(probeJson);
        foreach (IPAddress b in BroadcastAddresses())
        {
            try
            {
                udp.Send(msg, msg.Length, new IPEndPoint(b, ClassSyncCore.DiscoveryPort));
            }
            catch (Exception)
            {
                // a network that refuses broadcasts: the other addresses, or the typed address, still work
            }
        }

        DateTime until = DateTime.UtcNow.AddMilliseconds(listenMs);
        while (!cancel.IsCancellationRequested)
        {
            int left = (int)(until - DateTime.UtcNow).TotalMilliseconds;
            if (left <= 0) break;
            udp.Client.ReceiveTimeout = Math.Max(50, Math.Min(left, 500));
            IPEndPoint from = new(IPAddress.Any, 0);
            byte[] data;
            try
            {
                data = udp.Receive(ref from);
            }
            catch (SocketException)
            {
                continue; // the timeout slice ran out
            }

            if (data == null || data.Length == 0 || data.Length > 4096) continue;
            DiscoveryReply r = DiscoveryReply.Parse(Encoding.UTF8.GetString(data), out _);
            if (r == null) continue;
            string addr = from.Address.IsIPv4MappedToIPv6 ? from.Address.MapToIPv4().ToString() : from.Address.ToString();
            Found prev = found.FirstOrDefault(f => f.Reply.PhoneId == r.PhoneId);
            if (prev == null) found.Add(new Found { Reply = r, From = addr });
        }

        return found;
    }

    /// <summary>255.255.255.255 and the broadcast address of every IPv4 interface that is up (a /24 guess when the mask is unknown)</summary>
    public static List<IPAddress> BroadcastAddresses()
    {
        List<IPAddress> r = new() { IPAddress.Broadcast };
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (UnicastIPAddressInformation u in ni.GetIPProperties().UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(u.Address)) continue;
                    IPAddress mask = null;
                    try
                    {
                        mask = u.IPv4Mask;
                    }
                    catch (Exception)
                    {
                        // not on this platform
                    }

                    Add(r, Broadcast(u.Address, mask));
                }
            }
        }
        catch (Exception)
        {
            // the interface list is not available (some Android builds): the address the default route uses, as a /24
        }

        if (r.Count == 1)
        {
            try
            {
                using Socket s = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s.Connect(new IPEndPoint(IPAddress.Parse("10.255.255.255"), 9)); // no packet is sent: only picks the source address
                if (s.LocalEndPoint is IPEndPoint lep) Add(r, Broadcast(lep.Address, null));
            }
            catch (Exception)
            {
                // no network
            }
        }

        return r;
    }

    static void Add(List<IPAddress> r, IPAddress a)
    {
        if (a != null && !r.Contains(a)) r.Add(a);
    }

    static IPAddress Broadcast(IPAddress ip, IPAddress mask)
    {
        byte[] a = ip.GetAddressBytes();
        byte[] m = mask?.GetAddressBytes();
        if (m == null || m.Length != 4 || m.All(x => x == 0)) m = new byte[] { 255, 255, 255, 0 };
        byte[] b = new byte[4];
        for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
        return new IPAddress(b);
    }
}
