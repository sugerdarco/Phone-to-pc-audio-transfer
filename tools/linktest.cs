// Test tool for the phone <-> PC link. Build and run the self-test with tools\test.bat, or:
//   linktest selftest                      automated checks, exit code 0 = all passed
//   linktest phone [ip] [seconds] [loss%] [old] [quiet]   pretend to be a phone and play a tone on the PC app;
//                                          old = like build 4 (no pairing), quiet = almost silent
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
    public long Session = DateTime.UtcNow.Ticks;
    public uint Seq;
    public double Loss;
    public byte[] LastSent;
    public int OlderVersion;            // 1 or 2 = behave like an app from before build 5

    private readonly IPEndPoint pc;
    private UdpClient udp = NewSocket();
    private AudioCipher cipher;
    private HMACSHA256 controlMac;
    private long lastCounter;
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

    public byte[] Ask(byte[] q, string magic, int tries)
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

    public static double Amplitude = 6000;

    private static byte[] Tone(long seq)
    {
        var b = new byte[480];
        for (int k = 0; k < 120; k++)
        {
            short v = seq < 0 ? (short)0 : (short)(Math.Sin(2 * Math.PI * 440 * ((seq * 120 + k) % 48000) / 48000) * Amplitude);
            b[k * 4] = b[k * 4 + 2] = (byte)v; b[k * 4 + 1] = b[k * 4 + 3] = (byte)(v >> 8);
        }
        return b;
    }

    public bool Lean, LeanAllowed = true;
    public int LeanPackets;

    public byte[] Packet(uint seq)
    {
        if (Lean && OlderVersion == 0) { LeanPackets++; return cipher.Seal(Id, Session, seq, Link.Concat(Tone(seq), Tone(seq + 1)), true); }
        if (OlderVersion == 2) return Link.Concat(Link.Ascii("PAU2"), BitConverter.GetBytes(seq), Tone(seq), Tone((long)seq - 8));
        if (OlderVersion == 1) return Link.Concat(Link.Ascii("PAU1"), BitConverter.GetBytes(seq), Tone(seq * 2), Tone(seq * 2 + 1));
        return cipher.Seal(Id, Session, seq, Link.Concat(Tone(seq), Tone((long)seq - 8)), false);
    }

    public void SendRaw(byte[] p) { udp.Send(p, p.Length, pc); }

    /// <summary>The network stops but the phone keeps capturing. What it sends meanwhile is lost.</summary>
    public void Pause(double seconds) { Seq += (uint)(seconds * 400); Thread.Sleep((int)(seconds * 1000)); }

    public void Stream(double seconds)
    {
        var sw = Stopwatch.StartNew();
        uint first = Seq;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            while ((Seq - first) * (OlderVersion == 1 ? 5 : 2.5) <= sw.Elapsed.TotalMilliseconds)
            {
                byte[] p = Packet(Seq++);
                if (Lean && OlderVersion == 0) Seq++;       // two new chunks in one packet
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
        if (OlderVersion > 0)
        {
            if (Link.IsMagic(m, m.Length, "PAUK")) KeepAlives++;
            if (OlderVersion == 2 && Link.IsMagic(m, m.Length, "PAUN"))
                for (int i = 0; i < BitConverter.ToUInt16(m, 4); i++) { SendRaw(Packet(BitConverter.ToUInt32(m, 6 + 4 * i))); Resent++; }
            return;
        }
        if (!Link.IsMagic(m, m.Length, "PAC3") || m.Length < 21 + 16) return;
        int body = m.Length - 16;
        long counter = BitConverter.ToInt64(m, 12);
        if (!Link.SameBytes(controlMac.ComputeHash(m, 0, body), 0, m, body, 16)
            || BitConverter.ToInt64(m, 4) != Session || counter <= lastCounter) { BadControl++; return; }
        lastCounter = counter;
        if (m[20] == 'K') KeepAlives++;
        if (m[20] == 'L' && LeanAllowed) Lean = m[21] == 1;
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
    static Thread Puller(JitterBuffer jb, Func<bool> go, float[] peak) { return Puller(jb, go, peak, new long[1]); }

    static Thread Puller(JitterBuffer jb, Func<bool> go, float[] peak, long[] silentBlocks)
    {
        var t = new Thread(delegate()
        {
            var buf = new float[960 * 2];
            var sw = Stopwatch.StartNew();
            for (long i = 0; go(); i++)
            {
                while (sw.Elapsed.TotalMilliseconds < i * 20) Thread.Sleep(1);
                jb.Pull(buf, 960);
                float max = 0;
                foreach (float v in buf) max = Math.Max(max, Math.Abs(v));
                peak[0] = Math.Max(peak[0], max);
                if (max < 0.001f) silentBlocks[0]++;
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
        Protocol();
        Console.WriteLine(failures == 0 ? "ALL PASSED" : failures + " FAILED");
        return failures == 0 ? 0 : 1;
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
        var silent = new long[1];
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

        // Network pauses with the Music setting. A pause shorter than the buffer must not be heard at
        // all, and after a longer one the music goes on where it stopped.
        jb = new JitterBuffer();
        jb.SetTarget(2000, 4000);
        using (var rx = new AudioReceiver(jb, pcId, port))
        using (var phone = new FakePhone(pc, saved.Id))
        {
            rx.AddPhone(new PairedPhone(saved.Id, saved.Key, saved.Name, 0));
            rx.Start();
            phone.SetKey(saved.Key);
            var pauses = new List<string>();
            rx.Paused += delegate(string what) { lock (pauses) pauses.Add(what); };
            silent[0] = 0;
            Puller(jb, delegate { return go; }, peak, silent);
            phone.Stream(3.5);
            long before = silent[0];
            phone.Pause(1.5);
            phone.Stream(2.5);
            Check(jb.Underruns == 0 && silent[0] == before && jb.Concealed == 0, "1.5 s pause with a 2 s buffer isn't heard (silence " + (silent[0] - before) * 20 + " ms, lost " + jb.Concealed + ")");
            phone.Pause(3.5);
            phone.Stream(4);
            Thread.Sleep(1300);             // now the phone itself stops, without skipping any numbers
            phone.Stream(0.2);
            lock (pauses) Check(pauses.Count == 3 && pauses[0].Contains("(network)") && pauses[1].Contains("(network)") && pauses[2].Contains("phone stopped"), "log tells network pauses from phone pauses");
            Check(phone.LeanPackets > 500, "phone switched to half the packets");
            Check(jb.Underruns == 1 && jb.Concealed == 0 && jb.BufferedMs > 500, "3.5 s pause: one gap of " + (silent[0] - before) * 20 + " ms, nothing lost (" + jb.Concealed + "), buffer " + jb.BufferedMs + " ms");
            saved.LastSession = Math.Max(saved.LastSession, phone.Session);
        }

        // Phone apps from before pairing and encryption still play.
        foreach (int version in new int[] { 2, 1 })
        {
            jb = new JitterBuffer();
            using (var rx = new AudioReceiver(jb, pcId, port))
            using (var phone = new FakePhone(pc, Link.Random(8)))
            {
                rx.Start();
                peak[0] = 0;
                Puller(jb, delegate { return go; }, peak);
                byte[] r = phone.Ask(Link.Ascii("PAUD"), "PAUH", 5);
                phone.OlderVersion = version;
                phone.Loss = version == 2 ? 5 : 0;
                phone.Stream(3);
                Check(r != null && rx.OlderApp && phone.KeepAlives > 0 && jb.BufferedMs > 150 && jb.Concealed == 0 && jb.Underruns == 0
                      && Math.Abs(peak[0] - 6000 / 32768f) < 0.01,
                      "older phone app (PAU" + version + ") is found and plays, " + (version == 2 ? "5% loss repaired" : "nothing lost"));
                phone.SwitchNetwork(); phone.Seq = 0;
                phone.Stream(1);
                Check(jb.BufferedMs > 100, "older phone app (PAU" + version + ") plays again after a restart");
            }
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
            if (Array.IndexOf(args, "quiet") > 0) FakePhone.Amplitude = 10;
            if (Array.IndexOf(args, "old") > 0)
            {
                phone.OlderVersion = 2;
                phone.Stream(seconds);
                Console.WriteLine("Old app: sent {0}, dropped {1}, resent {2}, keep-alives {3}", phone.Seq, phone.Dropped, phone.Resent, phone.KeepAlives);
                return 0;
            }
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
            Console.WriteLine("Sent {0}, dropped {1} on purpose, resent {2}, keep-alives {3}",
                phone.Seq, phone.Dropped, phone.Resent, phone.KeepAlives);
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
        jb.SetTarget(2000, 4000);           // long enough that the phone is told to send half the packets
        using (var rx = new AudioReceiver(jb, Link.Random(8), port))
        {
            rx.Pairing.Requested += delegate(PairingRequest r) { Console.WriteLine("CODE " + r.Code); r.Decision = PairingRequest.Allowed; };
            rx.Start();
            Puller(jb, delegate { return go; }, peak);
            Console.WriteLine("READY");
            var sw = Stopwatch.StartNew();
            bool sent = false;
            int best = 0;
            long maxLost = 0, maxUnder = 0, recovered = 0, maxResent = 0;
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                Thread.Sleep(100);
                if (rx.CurrentPhone == null) { if (sent && !rx.Streaming) break; continue; }    // the phone finished
                best = Math.Max(best, jb.BufferedMs);
                maxLost = Math.Max(maxLost, jb.Concealed);
                maxUnder = Math.Max(maxUnder, jb.Underruns);
                recovered = Math.Max(recovered, jb.Recovered);
                maxResent = Math.Max(maxResent, jb.Resent);
                if (rx.Packets > 800) sent = true;
            }
            Console.WriteLine("packets {0}, rejected {1}, buffer {2} ms, repaired {3}, lost {4}, peak {5:F3}",
                rx.Packets, rx.Rejected, best, recovered, maxLost, peak[0]);
            Console.WriteLine("resent {0}, dropouts {1}, longest pause {2} ms", maxResent, maxUnder, rx.LongestGap);
            bool ok = rx.Packets > 1000 && rx.Rejected == 0 && best > 1500 && maxLost == 0 && maxUnder == 0 && maxResent > 300 && rx.LongestGap > 1000 && Math.Abs(peak[0] - 6000 / 32768f) < 0.01;
            Console.WriteLine(ok ? "SERVE PASSED" : "SERVE FAILED");
            go = false;
            return ok ? 0 : 1;
        }
    }
}
