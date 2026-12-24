// Test tool for the phone <-> PC link. Build and run the self-test with tools\test.bat, or:
//   linktest selftest                      automated checks, exit code 0 = all passed
//   linktest phone [ip] [seconds] [loss%]  pretend to be a phone: pair with the PC app and play a tone
//   linktest serve [port] [seconds]        pretend to be the PC app, allow any phone (used with InteropPhone.java)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AudioBridge;

/// <summary>The phone side of the protocol, in C#.</summary>
sealed class FakePhone : IDisposable
{
    public readonly byte[] Id;
    public byte[] Master;
    public string Code;
    public int KeepAlives, Resent, Dropped, BadControl;
    public readonly List<int> MediaKeys = new List<int>();
    public long Session = DateTime.UtcNow.Ticks;
    public uint Seq;
    public double Loss;
    public byte[] LastSent;

    private readonly IPEndPoint pc;
    private UdpClient udp = NewSocket();
    private AudioCipher cipher;
    private HMACSHA256 controlMac;
    private long lastCounter;
    private readonly HashSet<uint> seenIds = new HashSet<uint>();
    private readonly Random rnd = new Random(5);

    public FakePhone(IPEndPoint pc, byte[] id) { this.pc = pc; Id = id; }

    private static UdpClient NewSocket() { var u = new UdpClient(0); u.Client.ReceiveTimeout = 300; return u; }

    public void SwitchNetwork() { udp.Close(); udp = NewSocket(); }

    public void SetKey(byte[] master)
    {
        Master = master;
        cipher = new AudioCipher(master);
        controlMac = new HMACSHA256(Link.Derive(master, "control mac", new byte[0], 32));
    }

    private byte[] Ask(byte[] q, string magic, int tries)
    {
        for (int i = 0; i < tries; i++)
        {
            udp.Send(q, q.Length, pc);
            try
            {
                while (true)
                {
                    IPEndPoint ep = null;
                    byte[] r = udp.Receive(ref ep);
                    if (Link.IsMagic(r, r.Length, magic)) return r;
                    if (Link.IsMagic(r, r.Length, "PAP6")) return r;
                }
            }
            catch (SocketException) { }
        }
        return null;
    }

    /// <summary>pcId 8, paired 1, name; null = no answer.</summary>
    public byte[] Search()
    {
        byte[] r = Ask(Link.Concat(Link.Ascii("PAUD3"), Id), "PAUI", 5);
        return r == null ? null : Link.Slice(r, 4, r.Length - 4);
    }

    /// <summary>Runs pairing; confirms on the phone side as soon as the code is known.</summary>
    public bool Pair(string name, int seconds, bool wrongConfirm)
    {
        using (var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256))
        {
            byte[] pub = Link.PublicPoint(key);
            byte[] r2 = Ask(Link.Concat(Link.Ascii("PAP1"), Id, pub, Encoding.UTF8.GetBytes(name)), "PAP2", 5);
            if (r2 == null) return false;
            byte[] pcId = Link.Slice(r2, 4, 8), pcPub = Link.Slice(r2, 12, 65), commit = Link.Slice(r2, 77, 32);
            byte[] nonce = Link.Random(16);
            byte[] r4 = Ask(Link.Concat(Link.Ascii("PAP3"), Id, nonce), "PAP4", 5);
            if (r4 == null || !Link.IsMagic(r4, r4.Length, "PAP4")) return false;
            byte[] pcNonce = Link.Slice(r4, 12, 16);
            if (!Link.SameBytes(Link.Commit(pcPub, pub, pcNonce), 0, commit, 0, 32)) throw new Exception("PC broke its commitment");
            byte[] t = Link.Transcript(Id, pcId, pub, pcPub, nonce, pcNonce);
            byte[] master = Link.SharedKey(key, pcPub, t);
            Code = Link.Code(t);
            byte[] ok = Link.Derive(master, "phone ok", new byte[0], 16);
            if (wrongConfirm) ok[0] ^= 1;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                byte[] r6 = Ask(Link.Concat(Link.Ascii("PAP5"), Id, ok), "PAP6", 1);
                if (r6 != null && r6.Length == 21 && Link.SameBytes(Link.Derive(master, "pc status", new byte[] { r6[4] }, 16), 0, r6, 5, 16))
                {
                    if (r6[4] == 1) { SetKey(master); return true; }
                    if (r6[4] == 2) return false;
                }
                Thread.Sleep(200);
            }
            return false;
        }
    }

    private static byte[] Tone(long seq)
    {
        var b = new byte[480];
        for (int k = 0; k < 120; k++)
        {
            short v = seq < 0 ? (short)0 : (short)(Math.Sin(2 * Math.PI * 440 * ((seq * 120 + k) % 48000) / 48000) * 6000);
            b[k * 4] = b[k * 4 + 2] = (byte)v; b[k * 4 + 1] = b[k * 4 + 3] = (byte)(v >> 8);
        }
        return b;
    }

    public byte[] Packet(uint seq) { return cipher.Seal(Id, Session, seq, Link.Concat(Tone(seq), Tone((long)seq - 8))); }

    public void SendRaw(byte[] p) { udp.Send(p, p.Length, pc); }

    public void Stream(double seconds)
    {
        var sw = Stopwatch.StartNew();
        uint first = Seq;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            while ((Seq - first) * 2.5 <= sw.Elapsed.TotalMilliseconds)
            {
                byte[] p = Packet(Seq++);
                if (rnd.NextDouble() * 100 < Loss) { Dropped++; continue; }
                SendRaw(p);
                LastSent = p;
            }
            while (udp.Available > 0)
            {
                IPEndPoint ep = null;
                OnControl(udp.Receive(ref ep));
            }
            Thread.Sleep(1);
        }
    }

    private void OnControl(byte[] m)
    {
        if (!Link.IsMagic(m, m.Length, "PAC3") || m.Length < 21 + 16) return;
        int body = m.Length - 16;
        long counter = BitConverter.ToInt64(m, 12);
        if (!Link.SameBytes(controlMac.ComputeHash(m, 0, body), 0, m, body, 16)
            || BitConverter.ToInt64(m, 4) != Session || counter <= lastCounter) { BadControl++; return; }
        lastCounter = counter;
        if (m[20] == 'K') KeepAlives++;
        if (m[20] == 'M' && seenIds.Add(BitConverter.ToUInt32(m, 21))) MediaKeys.Add(m[25]);
        if (m[20] == 'N')
            for (int i = 0; i < BitConverter.ToUInt16(m, 21); i++)
                if (rnd.NextDouble() * 100 >= Loss) { SendRaw(Packet(BitConverter.ToUInt32(m, 23 + 4 * i))); Resent++; }
    }

    public void Dispose() { udp.Close(); }
}

static class LinkTest
{
    static int failures;

    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
        if (!ok) failures++;
    }

    /// <summary>Pulls audio in real time like the sound card would.</summary>
    static Thread Puller(JitterBuffer jb, Func<bool> go, float[] peak)
    {
        var t = new Thread(delegate()
        {
            var buf = new float[960 * 2];
            var sw = Stopwatch.StartNew();
            for (long i = 0; go(); i++)
            {
                while (sw.Elapsed.TotalMilliseconds < i * 20) Thread.Sleep(1);
                jb.Pull(buf, 960);
                foreach (float v in buf) peak[0] = Math.Max(peak[0], Math.Abs(v));
            }
        });
        t.IsBackground = true;
        t.Start();
        return t;
    }

    static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "selftest";
        if (mode == "phone") return Phone(args);
        if (mode == "serve") return Serve(args);
        Limits();
        Protocol();
        Console.WriteLine(failures == 0 ? "ALL PASSED" : failures + " FAILED");
        return failures == 0 ? 0 : 1;
    }

    static void Limits()
    {
        Console.WriteLine("Limiter");
        var rnd = new Random(3);
        var a = new float[48000 * 2];
        for (int i = 0; i < a.Length; i++) a[i] = (float)(rnd.NextDouble() * 1.9 - 0.95);
        var b = (float[])a.Clone();
        var lim = new Limiter();
        for (int at = 0; at < 48000; at += 960) { var x = new float[1920]; Array.Copy(b, at * 2, x, 0, 1920); lim.Process(x, 960, 1f); Array.Copy(x, 0, b, at * 2, 1920); }
        bool exact = true;
        for (int i = 127 * 2; i < b.Length; i++) if (b[i] != a[i - 127 * 2]) exact = false;
        Check(exact, "normal volume passes bit-exact");

        // 150% volume, bursts: never above the ceiling, and no sudden gain steps.
        float max = 0, worstStep = 0, prev = 1;
        var y = new float[1920];
        for (int block = 0; block < 200; block++)
        {
            for (int i = 0; i < 960; i++)
            {
                double amp = (block / 10) % 2 == 0 ? 1.5 : 0.3;
                y[i * 2] = (float)(amp * Math.Sin(2 * Math.PI * 100 * (block * 960 + i) / 48000.0));
                y[i * 2 + 1] = (float)(amp * 0.5);          // constant, so its level shows the gain
            }
            lim.Process(y, 960, 0.98f);
            for (int i = 0; i < 960; i++)
            {
                max = Math.Max(max, Math.Max(Math.Abs(y[i * 2]), Math.Abs(y[i * 2 + 1])));
                if (block % 10 > 0) worstStep = Math.Max(worstStep, Math.Abs(y[i * 2 + 1] / prev - 1));
                prev = y[i * 2 + 1];
            }
        }
        Check(max <= 0.98f + 1e-5f && max > 0.9f, "boosted peaks stay at or below the ceiling (max " + max.ToString("F4") + ")");
        Check(worstStep < 0.01f, "gain moves smoothly (largest step " + (worstStep * 100).ToString("F3") + "%)");
    }

    static void Protocol()
    {
        const int port = 46999;
        Console.WriteLine("Link");
        var jb = new JitterBuffer();
        byte[] pcId = Link.Random(8);
        PairedPhone saved = null;
        int decision = PairingRequest.Allowed;
        PairingRequest last = null;
        bool go = true;
        var peak = new float[1];
        var pc = new IPEndPoint(IPAddress.Loopback, port);
        using (var rx = new AudioReceiver(jb, pcId, port))
        using (var phone = new FakePhone(pc, Link.Random(8)))
        {
            rx.PhoneChanged += delegate(PairedPhone p) { saved = p; };
            rx.Pairing.Requested += delegate(PairingRequest r) { last = r; if (decision != 0) r.Decision = decision; };
            rx.Start();
            Puller(jb, delegate { return go; }, peak);

            byte[] s = phone.Search();
            Check(s != null && Link.SameBytes(s, 0, pcId, 0, 8) && s[8] == 0, "search finds the PC, not paired yet");

            Check(!phone.Pair("Wrong", 2, true) && saved == null, "a wrong confirmation doesn't pair");
            Thread.Sleep(6200);     // the PC gives up on that attempt
            Check(phone.Pair("Test phone", 5, false), "pairing succeeds");
            Check(saved != null && saved.Name == "Test phone" && Link.SameBytes(saved.Key, 0, phone.Master, 0, 32), "both sides hold the same key");
            Check(last.Code == phone.Code && last.Code.Length == 7, "both sides show the same code (" + phone.Code + ")");
            s = phone.Search();
            Check(s != null && s[8] == 1, "search now says paired");

            phone.Loss = 5;
            phone.Stream(6);
            Check(rx.CurrentPhone == "Test phone" && jb.BufferedMs > 150, "audio plays, buffer " + jb.BufferedMs + " ms");
            Check(jb.Underruns == 0 && jb.Concealed == 0, "5% loss fully repaired (dropped " + phone.Dropped + ", repaired " + jb.Recovered + ", resent " + phone.Resent + ")");
            Check(phone.KeepAlives >= 4 && phone.BadControl == 0, "PC keep-alives verified: " + phone.KeepAlives);
            Check(Math.Abs(peak[0] - 6000 / 32768f) < 0.01, "decrypted tone has the right level");

            rx.SendMediaKey(AudioReceiver.MediaKey.Next);
            rx.SendMediaKey(AudioReceiver.MediaKey.PlayPause);
            phone.Stream(0.5);
            Check(phone.MediaKeys.Count == 2 && phone.MediaKeys.Contains(1) && phone.MediaKeys.Contains(2), "media keys arrive exactly once");

            long under = jb.Underruns, lost = jb.Concealed;
            phone.SwitchNetwork();
            phone.Stream(2);
            Check(jb.Underruns == under && jb.Concealed == lost && phone.KeepAlives >= 6, "changing address mid-song doesn't interrupt");

            byte[] recorded = (byte[])phone.LastSent.Clone();
            byte[] forged = phone.Packet(phone.Seq + 50);
            forged[100] ^= 1;
            long rejected = rx.Rejected;
            phone.SendRaw(forged);
            Thread.Sleep(100);
            Check(rx.Rejected == rejected + 1, "altered packet rejected");

            using (var stranger = new FakePhone(pc, Link.Random(8)))
            {
                stranger.SetKey(Link.Random(32));
                long before = rx.Packets;
                stranger.Stream(0.3);
                Check(rx.Packets == before && rx.StrangerSending, "unpaired phone is ignored and reported");
            }

            Thread.Sleep(1700);
            long packets = rx.Packets;
            phone.SendRaw(recorded);
            Thread.Sleep(100);
            Check(rx.Packets == packets && rx.CurrentSender == null, "replayed packet ignored after the stream stopped");

            phone.Stream(1.5);
            Check(rx.CurrentPhone != null && jb.BufferedMs > 100, "same session resumes after a gap");

            byte[] oldSession = phone.Packet(phone.Seq + 1000);
            phone.Session++; phone.Seq = 0;
            phone.Stream(1.5);
            Check(rx.CurrentPhone != null && jb.BufferedMs > 100, "restarted phone app plays at once");
            packets = rx.Packets;
            phone.SendRaw(oldSession);
            Thread.Sleep(100);
            Check(rx.Packets == packets, "packet from an older session ignored");
        }

        // The sound device takes 700 ms to open: playback must still start at the chosen delay.
        jb = new JitterBuffer();
        using (var rx = new AudioReceiver(jb, pcId, port))
        using (var phone = new FakePhone(pc, saved.Id))
        {
            rx.AddPhone(new PairedPhone(saved.Id, saved.Key, saved.Name, 0));
            rx.Start();
            phone.SetKey(saved.Key);
            phone.Stream(1.0);
            Puller(jb, delegate { return go; }, peak);
            phone.Stream(1.0);
            Check(jb.BufferedMs > 240 && jb.BufferedMs < 360 && jb.Jumps == 0, "slow sound device: buffer still " + jb.BufferedMs + " ms");
            saved.LastSession = phone.Session;
        }

        // The PC app restarts while the phone keeps streaming.
        jb = new JitterBuffer();
        using (var rx = new AudioReceiver(jb, pcId, port))
        using (var phone = new FakePhone(pc, saved.Id))
        {
            rx.AddPhone(new PairedPhone(saved.Id, saved.Key, saved.Name, saved.LastSession));
            rx.Start();
            Puller(jb, delegate { return go; }, peak);
            phone.SetKey(saved.Key);
            phone.Session = saved.LastSession;
            phone.Seq = 5000;
            phone.Stream(1.5);
            Check(rx.CurrentPhone != null && phone.KeepAlives > 0, "PC app restart: the running stream is picked up again");

            decision = PairingRequest.Rejected;
            rx.Pairing.Requested += delegate(PairingRequest r) { r.Decision = decision; };
            using (var other = new FakePhone(pc, Link.Random(8)))
                Check(!other.Pair("Nope", 3, false) && rx.PhoneCount == 1, "rejected phone isn't paired");
        }
        go = false;
    }

    static int Phone(string[] args)
    {
        var pc = new IPEndPoint(args.Length > 1 ? IPAddress.Parse(args[1]) : IPAddress.Loopback, AudioReceiver.DefaultPort);
        double seconds = args.Length > 2 ? double.Parse(args[2]) : 5;
        string port = Environment.GetEnvironmentVariable("AUDIOBRIDGE_PORT");
        if (port != null) pc.Port = int.Parse(port);
        string keyFile = Path.Combine(Path.GetTempPath(), "audiobridge-fakephone.key");   // id 8 + key 32
        byte[] stored = File.Exists(keyFile) ? File.ReadAllBytes(keyFile) : null;
        using (var phone = new FakePhone(pc, stored != null ? Link.Slice(stored, 0, 8) : Link.Random(8)))
        {
            phone.Loss = args.Length > 3 ? double.Parse(args[3]) : 0;
            byte[] s = phone.Search();
            if (s == null) { Console.WriteLine("No PC answered at " + pc); return 1; }
            Console.WriteLine("Found " + Encoding.UTF8.GetString(s, 9, s.Length - 9) + (s[8] == 1 ? " (paired)" : ""));
            if (stored != null && s[8] == 1) phone.SetKey(Link.Slice(stored, 8, 32));
            else
            {
                Console.WriteLine("Pairing: click Allow on the PC");
                if (!phone.Pair("Fake phone", 60, false)) { Console.WriteLine("Not paired"); return 1; }
                File.WriteAllBytes(keyFile, Link.Concat(phone.Id, phone.Master));
            }
            phone.Stream(seconds);
            Console.WriteLine("Sent {0}, dropped {1} on purpose, resent {2}, keep-alives {3}, media keys [{4}]",
                phone.Seq, phone.Dropped, phone.Resent, phone.KeepAlives, string.Join(",", phone.MediaKeys));
        }
        return 0;
    }

    static int Serve(string[] args)
    {
        int port = args.Length > 1 ? int.Parse(args[1]) : 46999;
        double seconds = args.Length > 2 ? double.Parse(args[2]) : 20;
        var jb = new JitterBuffer();
        bool go = true;
        var peak = new float[1];
        using (var rx = new AudioReceiver(jb, Link.Random(8), port))
        {
            rx.Pairing.Requested += delegate(PairingRequest r) { Console.WriteLine("CODE " + r.Code); r.Decision = PairingRequest.Allowed; };
            rx.Start();
            Puller(jb, delegate { return go; }, peak);
            Console.WriteLine("READY");
            var sw = Stopwatch.StartNew();
            bool sent = false;
            int best = 0;
            long maxLost = 0, maxUnder = 0, recovered = 0;
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                Thread.Sleep(100);
                if (rx.CurrentPhone == null) { if (sent) break; continue; }     // the phone finished
                best = Math.Max(best, jb.BufferedMs);
                maxLost = Math.Max(maxLost, jb.Concealed);
                maxUnder = Math.Max(maxUnder, jb.Underruns);
                recovered = Math.Max(recovered, jb.Recovered);
                if (!sent && rx.Packets > 800) { rx.SendMediaKey(AudioReceiver.MediaKey.Next); sent = true; }
            }
            Console.WriteLine("packets {0}, rejected {1}, buffer {2} ms, repaired {3}, lost {4}, peak {5:F3}",
                rx.Packets, rx.Rejected, best, recovered, maxLost, peak[0]);
            bool ok = rx.Packets > 1000 && rx.Rejected == 0 && best > 150 && maxLost == 0 && Math.Abs(peak[0] - 6000 / 32768f) < 0.01;
            Console.WriteLine(ok ? "SERVE PASSED" : "SERVE FAILED");
            go = false;
            return ok ? 0 : 1;
        }
    }
}
