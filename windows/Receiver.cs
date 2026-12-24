// UDP receiver + music-grade jitter buffer. The packet formats are described in Link.cs.
// Each audio packet carries 2.5 ms of 48 kHz stereo s16le PCM plus a copy of the audio from 20 ms
// earlier, which repairs single losses at once; anything else missing is requested again.
//
// Works the same over Wi-Fi, phone hotspot, or USB tethering (a network over the cable).
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace AudioBridge
{
    /// <summary>
    /// Sequence-indexed jitter buffer for music.
    ///  * Missing packets are first repaired from the redundant copy, then re-requested from the
    ///    phone (several tries) while they are still in the future of the play position.
    ///  * Phone/PC clock drift is absorbed by a 64-tap Kaiser-windowed sinc resampler whose speed
    ///    moves by at most +/-0.05% (inaudible; no clicks, no sample drops).
    ///  * Underruns and catch-up jumps fade out/in instead of cutting.
    /// </summary>
    internal sealed class JitterBuffer
    {
        public const int SampleRate = 48000;
        public const int ChunkFrames = 120;                 // 2.5 ms
        public const int ChunkBytes = ChunkFrames * 4;      // 480
        public const int RedundancyDistance = 8;            // chunks (20 ms)
        private const int Slots = 4096;                     // 10.24 s of packets
        private const int Taps = 64, Half = 32, Phases = 512;
        private const int InSize = 8192, InMask = InSize - 1;
        private const int FadeFrames = 480;                 // 10 ms
        private const double MaxDeviation = 0.0005;         // +/-500 ppm
        private const double RefillDeviation = 0.004;       // 0.4% slower (7 cents) while rebuilding a growing buffer
        private const int ResumeFrames = 1000 * 48;         // enough to go on after a long pause; the rest builds up while playing
        private const int NackIntervalMs = 25;              // doubles with every try, up to the maximum
        private const int MaxNackIntervalMs = 200;
        private const int MaxNacksPerRound = 20;            // so catching up doesn't choke a weak Wi-Fi
        private const int FirstNackDelayMs = 15;

        /// <summary>Millisecond clock (replaceable for offline simulation).</summary>
        public Func<int> Clock = delegate { return Environment.TickCount; };

        private static readonly float[] Table = BuildTable();

        private readonly short[][] slot = new short[Slots][];
        private readonly long[] slotSeq = new long[Slots];
        private readonly long[] nackSeq = new long[Slots];
        private readonly int[] nackTick = new int[Slots];
        private readonly byte[] nackTries = new byte[Slots];
        private readonly object gate = new object();

        private bool started;
        private long sessionStart;
        private long highest = -1;
        private bool primed;
        private long playSeq;               // last chunk moved into the resampler input

        private readonly float[] inL = new float[InSize], inR = new float[InSize];
        private long inWrite;               // absolute frames written to the input ring
        private double pos;                 // absolute input position of the next output frame
        private readonly float[] lastChunk = new float[ChunkFrames * 2];
        private int concealRun;
        private bool rampNext;

        private double avgLag = -1;
        private int blocksSincePrime;
        private double ratio = 1.0;
        private int targetFrames = 300 * 48;
        private int baseFrames = 300 * 48, maxFrames = 300 * 48;
        private const int StallMarginMs = 250, LongestStallMs = 10000;
        private bool dry;                   // ran out of audio; dryTick says when
        private int dryTick;
        private bool returned;              // the network is back after running dry; returnTick says when
        private int returnTick;
        private int fadeIn, fadeOut;
        private bool jumpAfterFade;
        private float lastOutL, lastOutR;

        public long Underruns, Recovered, Resent, Concealed, Jumps;
        public volatile int Peak;           // 0..32767
        public volatile float DriftPpm;

        public JitterBuffer()
        {
            for (int i = 0; i < Slots; i++) { slot[i] = new short[ChunkFrames * 2]; slotSeq[i] = -1; nackSeq[i] = -1; }
        }

        private static float[] BuildTable()
        {
            // Fractional-delay windowed sinc. Phase 0 is an exact unit impulse, so with no drift
            // correction the output equals the input sample-for-sample.
            const double beta = 8.6;
            var t = new float[(Phases + 1) * Taps];
            double i0b = BesselI0(beta);
            for (int p = 0; p <= Phases; p++)
            {
                double f = (double)p / Phases, sum = 0;
                var row = new double[Taps];
                for (int k = 0; k < Taps; k++)
                {
                    double x = (k - (Half - 1)) - f;            // distance from the output point
                    double sinc = Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
                    double r = x / Half;
                    double w = Math.Abs(r) >= 1 ? 0 : BesselI0(beta * Math.Sqrt(1 - r * r)) / i0b;
                    row[k] = sinc * w;
                    sum += row[k];
                }
                for (int k = 0; k < Taps; k++) t[p * Taps + k] = (float)(row[k] / sum);
            }
            return t;
        }

        private static double BesselI0(double x)
        {
            double sum = 1, term = 1, q = x * x / 4;
            for (int k = 1; k < 50; k++) { term *= q / (k * k); sum += term; if (term < 1e-12 * sum) break; }
            return sum;
        }

        private static int Idx(long seq) { return (int)(((seq % Slots) + Slots) % Slots); }

        /// <summary>Sets a fixed delay. For one that grows when needed use SetTarget.</summary>
        public int TargetMs
        {
            get { lock (gate) return targetFrames / 48; }
            set { SetTarget(value, value); }
        }

        /// <summary>
        /// Starts with a delay of ms. When the network pauses for longer than that, the delay grows
        /// to the length of that pause plus a margin (up to maxMs), so the next one can't be heard.
        /// The music goes on where it stopped, so a pause delays it but doesn't cut anything out.
        /// </summary>
        public void SetTarget(int ms, int maxMs)
        {
            lock (gate) { targetFrames = baseFrames = ms * 48; maxFrames = maxMs * 48; avgLag = -1; }
        }

        /// <summary>A new phone or session: forget what earlier networks were like, count from zero.</summary>
        public void NewSession()
        {
            lock (gate)
            {
                Reset();
                targetFrames = baseFrames;
                Underruns = Recovered = Resent = Concealed = Jumps = 0;
            }
        }

        public int BufferedMs
        {
            get { lock (gate) return primed ? (int)(LagFrames() / 48) : 0; }
        }

        private long LagFrames()
        {
            return (highest - playSeq) * ChunkFrames + (inWrite - (long)pos);
        }

        public void Reset()
        {
            lock (gate)
            {
                started = false; highest = -1; primed = false; avgLag = -1; ratio = 1.0;
                concealRun = 0; fadeOut = 0; jumpAfterFade = false; dry = returned = false;
                for (int i = 0; i < Slots; i++) { slotSeq[i] = -1; nackSeq[i] = -1; }
            }
        }

        public long Unwrap(uint seq)
        {
            lock (gate) return highest < 0 ? seq : highest + unchecked((int)(seq - (uint)highest));
        }

        public void Push(long seq, byte[] buf, int mainOffset, int redundantOffset)
        {
            lock (gate)
            {
                if (!started) { started = true; highest = seq - 1; sessionStart = seq; }
                Store(seq, buf, mainOffset, false);
                if (redundantOffset >= 0 && seq - RedundancyDistance >= sessionStart)
                    Store(seq - RedundancyDistance, buf, redundantOffset, true);
                if (seq > highest) highest = seq;
                if (!primed) TryStart();
            }
        }

        /// <summary>First packet to play once playback (re)starts.</summary>
        private long FirstWanted()
        {
            if (dry) return Math.Max(playSeq + 1, highest - maxFrames / ChunkFrames + 1);     // go on where it stopped
            return Math.Max(sessionStart, highest - targetFrames / ChunkFrames + 1);
        }

        private void TryStart()
        {
            if (!dry)
            {
                int target = targetFrames / ChunkFrames;
                long first = FirstWanted();
                if (highest - first + 1 >= target * 9 / 10 && CountValid(first, highest) >= target * 9 / 10) Prime(first - 1);
                return;
            }

            int now = Clock();
            if (!returned)
            {
                // The pause lasted as long as the buffer did, plus the wait since it ran dry.
                returned = true;
                returnTick = now;
                int waited = now - dryTick;
                if (waited < LongestStallMs) targetFrames = Math.Max(targetFrames, Math.Min(maxFrames, targetFrames + (waited + StallMarginMs) * 48));
            }
            int need = Math.Min(targetFrames, ResumeFrames) / ChunkFrames;
            long start = FirstWanted();
            if (highest - start + 1 < need) return;
            // Start as soon as the beginning is complete; the rest is still being resent meanwhile.
            int head = Math.Min(need, 400 * 48 / ChunkFrames);
            if (CountValid(start, start + head - 1) >= head * 95 / 100) { dry = false; Prime(start - 1); return; }
            if (now - returnTick < 800) return;
            // The phone no longer has that part: go on with the first stretch that did arrive.
            for (long s = start + 1; s + need <= highest + 1; s += 4)
                if (CountValid(s, s + head - 1) >= head * 95 / 100) { dry = false; Prime(s - 1); return; }
        }

        private void Prime(long beforeFirst)
        {
            primed = true;
            playSeq = beforeFirst;
            Array.Clear(inL, 0, InSize);
            Array.Clear(inR, 0, InSize);
            inWrite = Half;
            pos = Half;
            fadeIn = FadeFrames;
            fadeOut = 0;
            jumpAfterFade = false;
            concealRun = 0;
            avgLag = -1;
            blocksSincePrime = 0;
        }

        private int CountValid(long from, long to)
        {
            int n = 0;
            for (long s = from; s <= to; s++) if (slotSeq[Idx(s)] == s) n++;
            return n;
        }

        private void Store(long seq, byte[] buf, int offset, bool redundant)
        {
            if (seq < sessionStart || (primed && seq <= playSeq) || seq <= highest - Slots) return;
            int i = Idx(seq);
            if (slotSeq[i] == seq) return;
            short[] d = slot[i];
            for (int k = 0; k < ChunkFrames * 2; k++)
                d[k] = (short)(buf[offset + k * 2] | (buf[offset + k * 2 + 1] << 8));
            slotSeq[i] = seq;
            if (redundant) Recovered++;
            else if (nackSeq[i] == seq && nackTries[i] > 0) Resent++;
        }

        /// <summary>Missing packets that are still worth asking the phone for.</summary>
        public int CollectMissing(uint[] output)
        {
            lock (gate)
            {
                if (!started) return 0;
                long from = primed ? playSeq + 1 : FirstWanted();
                long to = highest - 2; // tolerate a little reordering
                int now = Clock(), n = 0;
                int limit = Math.Min(output.Length, MaxNacksPerRound);
                for (long s = from; s <= to && n < limit; s++)
                {
                    int i = Idx(s);
                    if (slotSeq[i] == s) continue;
                    // First noticed: give it 15 ms to arrive late/out of order before asking.
                    if (nackSeq[i] != s) { nackSeq[i] = s; nackTries[i] = 0; nackTick[i] = now + FirstNackDelayMs; }
                    if (now - nackTick[i] < 0) continue;
                    // Keeps asking until the audio is due.
                    int wait = Math.Min(MaxNackIntervalMs, NackIntervalMs << Math.Min((int)nackTries[i], 5));
                    if (nackTries[i] < 255) nackTries[i]++;
                    nackTick[i] = now + wait;           // earliest next try
                    output[n++] = unchecked((uint)s);
                }
                return n;
            }
        }

        /// <summary>Fills dst (interleaved stereo float) with frames of output.</summary>
        public void Pull(float[] dst, int frames)
        {
            float peak = 0;
            lock (gate)
            {
                if (!primed)
                {
                    FadeTail(dst, 0, frames);
                    Peak = 0;
                    return;
                }

                // --- drift control (once per block) ---
                long lag = LagFrames();
                if (blocksSincePrime == 0 && lag > targetFrames + SampleRate / 50)
                {
                    // Audio piled up while the sound device was opening. Nothing has been heard yet,
                    // so start at the right delay instead of jumping later.
                    Prime(highest - targetFrames / ChunkFrames);
                    lag = LagFrames();
                }
                avgLag = avgLag < 0 ? lag : avgLag + (lag - avgLag) * 0.003;      // ~6 s smoothing
                double errSec = (avgLag - targetFrames) / SampleRate;
                double slowest = maxFrames > baseFrames ? RefillDeviation : MaxDeviation;
                double want = 1.0 + Math.Max(-slowest, Math.Min(MaxDeviation, errSec * 0.004)); // gentle: smooth pitch matters more than exact delay
                ratio += (want - ratio) * 0.02;
                DriftPpm = (float)((ratio - 1.0) * 1e6);

                // Way too much audio queued (after a long Wi-Fi stall or a burst at start-up):
                // fade out and jump back to the target delay once, instead of creeping down for minutes.
                blocksSincePrime++;
                bool hugeNow = lag > targetFrames * 2 + SampleRate / 2;
                bool tooHighSettled = blocksSincePrime > 500 && avgLag > targetFrames + Math.Max(SampleRate / 10, targetFrames / 2);
                if (!jumpAfterFade && (hugeNow || tooHighSettled))
                {
                    jumpAfterFade = true;
                    fadeOut = FadeFrames;
                }

                for (int i = 0; i < frames; i++)
                {
                    if (jumpAfterFade && fadeOut == 0)
                    {
                        Jumps++;
                        Prime(highest - targetFrames / ChunkFrames);
                    }

                    long n = (long)pos;
                    while (inWrite - n < Half + 1)
                    {
                        if (!LoadNext())
                        {
                            primed = false;          // network underrun: fade out, re-buffer
                            Underruns++;
                            dry = true;
                            returned = false;
                            dryTick = Clock();
                            FadeTail(dst, i, frames);
                            Peak = (int)(Math.Min(1f, peak) * 32767);
                            return;
                        }
                    }

                    double frac = pos - n;
                    double ph = frac * Phases;
                    int p0 = (int)ph;
                    float pf = (float)(ph - p0);
                    int t0 = p0 * Taps, t1 = t0 + Taps;
                    long start = n - (Half - 1);
                    float l = 0, r = 0;
                    if (p0 == 0 && pf == 0f)
                    {
                        int c = (int)((start + Half - 1) & InMask);
                        l = inL[c]; r = inR[c];
                    }
                    else
                    {
                        for (int k = 0; k < Taps; k++)
                        {
                            float c = Table[t0 + k] + (Table[t1 + k] - Table[t0 + k]) * pf;
                            int x = (int)((start + k) & InMask);
                            l += inL[x] * c;
                            r += inR[x] * c;
                        }
                    }
                    pos += ratio;

                    float g = 1f;
                    if (fadeIn > 0) { g *= 1f - (float)fadeIn / FadeFrames; fadeIn--; }
                    if (fadeOut > 0) { g *= (float)fadeOut / FadeFrames; fadeOut--; }
                    else if (jumpAfterFade) g = 0;
                    l *= g; r *= g;
                    dst[i * 2] = l; dst[i * 2 + 1] = r;
                    lastOutL = l; lastOutR = r;
                    float al = l < 0 ? -l : l, ar = r < 0 ? -r : r;
                    if (al > peak) peak = al;
                    if (ar > peak) peak = ar;
                }
            }
            Peak = (int)(Math.Min(1f, peak) * 32767);
        }

        /// <summary>Moves the next packet into the resampler input. False = nothing to play yet.</summary>
        private bool LoadNext()
        {
            long next = playSeq + 1;
            if (next > highest) return false;
            playSeq = next;
            int i = Idx(next);
            int w = (int)(inWrite & InMask);
            if (slotSeq[i] == next)
            {
                short[] d = slot[i];
                bool ramp = rampNext;
                for (int k = 0; k < ChunkFrames; k++)
                {
                    float gk = ramp ? (float)k / ChunkFrames : 1f;
                    float l = d[k * 2] / 32768f * gk, r = d[k * 2 + 1] / 32768f * gk;
                    lastChunk[k * 2] = l; lastChunk[k * 2 + 1] = r;
                    inL[(w + k) & InMask] = l; inR[(w + k) & InMask] = r;
                }
                rampNext = false;
                concealRun = 0;
            }
            else
            {
                // Lost even after resend requests: play the previous 2.5 ms backwards, fading to
                // silence. Backwards, because then it starts exactly where the sound stopped: no click.
                Concealed++;
                for (int k = 0; k < ChunkFrames; k++)
                {
                    float gk = concealRun == 0 ? 1f - (float)k / ChunkFrames : 0f;
                    int m = (ChunkFrames - 1 - k) * 2;
                    inL[(w + k) & InMask] = lastChunk[m] * gk;
                    inR[(w + k) & InMask] = lastChunk[m + 1] * gk;
                }
                concealRun++;
                rampNext = true;
            }
            inWrite += ChunkFrames;
            return true;
        }

        private void FadeTail(float[] dst, int from, int frames)
        {
            float l0 = lastOutL, r0 = lastOutR;
            for (int i = from, k = 0; i < frames; i++, k++)
            {
                float g = k < FadeFrames ? 1f - (float)k / FadeFrames : 0f;
                dst[i * 2] = l0 * g; dst[i * 2 + 1] = r0 * g;
            }
            lastOutL = 0; lastOutR = 0;
        }
    }

    /// <summary>UDP side: finds out which packets are genuine, answers searches and pairing, asks for resends.</summary>
    internal sealed class AudioReceiver : IDisposable
    {
        public const int DefaultPort = 45999;

        private const int SIO_UDP_CONNRESET = -1744830452;
        private const int StaleMs = 1000;                   // silence after which another phone may take over
        private const int LeanFromMs = 1000;

        private readonly JitterBuffer buffer;
        private readonly byte[] pcId;
        private readonly Dictionary<ulong, PairedPhone> phones = new Dictionary<ulong, PairedPhone>();
        private Socket udp;
        private Thread thread, nackThread;
        private volatile bool running;
        private volatile IPEndPoint sender;
        private volatile PairedPhone current;
        private volatile int lastPacketTick;
        private volatile int strangerTick;
        private volatile bool strangerSeen;

        public readonly int Port;
        public readonly PairingHost Pairing;
        public long Packets, Rejected;
        /// <summary>Longest pause between packets in this session, in ms. Shows how the network behaves.</summary>
        public volatile int LongestGap;
        public volatile string Error;

        /// <summary>A phone was paired or started a new session: save it. Fires on the network thread.</summary>
        public event Action<PairedPhone> PhoneChanged;

        /// <summary>A pause of over a second ended; the text says how long and who paused. Fires on the network thread.</summary>
        public event Action<string> Paused;

        private void ReportPause(int ms, long chunksMissed)
        {
            Action<string> ev = Paused;
            if (ev == null || ms < 1000) return;
            // The phone numbers its audio in real time: if the numbers moved on, it kept sending and the
            // network lost it; if not, the phone itself had stopped.
            bool network = chunksMissed * 2.5 > ms * 0.6;
            ev("no audio arrived for " + ms + " ms (" + (network ? "network" : "phone stopped sending") + "), buffer setting " + buffer.TargetMs + " ms");
        }

        public AudioReceiver(JitterBuffer buffer, byte[] pcId, int port)
        {
            this.buffer = buffer;
            this.pcId = pcId;
            Port = port;
            Pairing = new PairingHost(pcId, Environment.MachineName);
            Pairing.Paired += delegate(PairedPhone p) { AddPhone(p); Changed(p); };
        }

        public void AddPhone(PairedPhone p) { lock (phones) phones[p.IdNumber] = p; }

        public int PhoneCount { get { lock (phones) return phones.Count; } }

        public void ForgetPhones()
        {
            lock (phones) phones.Clear();
            current = null;
            sender = null;
        }

        private PairedPhone Find(byte[] packet)
        {
            PairedPhone p;
            lock (phones) return phones.TryGetValue(BitConverter.ToUInt64(packet, 4), out p) ? p : null;
        }

        private void Changed(PairedPhone p)
        {
            Action<PairedPhone> ev = PhoneChanged;
            if (ev != null) ev(p);
        }

        private bool HeardWithin(int ms) { return sender != null && Environment.TickCount - lastPacketTick <= ms; }

        public IPAddress CurrentSender
        {
            get { IPEndPoint s = sender; return s != null && HeardWithin(1500) ? s.Address : null; }
        }

        public string CurrentPhone
        {
            get { PairedPhone p = current; return p != null && HeardWithin(1500) ? p.Name : null; }
        }

        /// <summary>True while audio output is worth keeping open.</summary>
        public bool Streaming { get { return HeardWithin(15000); } }

        /// <summary>A phone without a (valid) pairing is sending audio.</summary>
        public bool StrangerSending { get { return strangerSeen && Environment.TickCount - strangerTick < 3000; } }

        public void Start()
        {
            udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.ReceiveBufferSize = 4 << 20;
            try { udp.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null); } catch { }
            udp.Bind(new IPEndPoint(IPAddress.Any, Port));
            running = true;
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Name = "udp-rx";
            thread.Priority = ThreadPriority.Highest;
            thread.Start();
            nackThread = new Thread(NackLoop);
            nackThread.IsBackground = true;
            nackThread.Name = "udp-nack";
            nackThread.Priority = ThreadPriority.AboveNormal;
            nackThread.Start();
        }

        private void Loop()
        {
            var buf = new byte[4096];
            var plain = new byte[Link.PlainBytes];
            byte[] name = Encoding.UTF8.GetBytes(Environment.MachineName);
            while (running)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try { n = udp.ReceiveFrom(buf, ref from); }
                catch (SocketException ex)
                {
                    if (!running) break;
                    if (ex.SocketErrorCode == SocketError.ConnectionReset || ex.SocketErrorCode == SocketError.MessageSize) continue;
                    // Adapters come and go (USB unplugged, Wi-Fi switched): keep listening.
                    Error = "Network: " + ex.Message;
                    Thread.Sleep(200);
                    continue;
                }
                catch (ObjectDisposedException) { break; }

                try
                {
                    byte[] reply = null;
                    if (n == Link.AudioBytes && (Link.IsMagic(buf, n, "PAU3") || Link.IsMagic(buf, n, "PAU4"))) OnAudio(buf, plain, (IPEndPoint)from);
                    else if (n == 5 + Link.IdBytes && Link.IsMagic(buf, n, "PAUD3"))
                    {
                        ulong id = BitConverter.ToUInt64(buf, 5);
                        bool known;
                        lock (phones) known = phones.ContainsKey(id);
                        reply = Link.Concat(Link.Ascii("PAUI"), pcId, new byte[] { (byte)(known ? 1 : 0) }, name);
                    }
                    else if (Link.IsMagic(buf, n, "PAP")) reply = Pairing.Handle(buf, n);
                    else if (Link.IsMagic(buf, n, "PAU2") && n == 8 + Link.PlainBytes) OnOlderAudio(buf, 1, (IPEndPoint)from);
                    else if (Link.IsMagic(buf, n, "PAU1") && n == 8 + Link.PlainBytes) OnOlderAudio(buf, 2, (IPEndPoint)from);
                    else if (n == 4 && Link.IsMagic(buf, n, "PAUD")) reply = Link.Concat(Link.Ascii("PAUH"), name);
                    if (reply != null) udp.SendTo(reply, from);
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { break; }
                catch (System.Security.Cryptography.CryptographicException) { }
            }
        }

        // Phone apps up to build 4: same audio, but without pairing and encryption.
        //   "PAU2" | seq 4 | chunk[seq] | chunk[seq-8]     "PAU1" | seq 4 | two chunks in a row, no resends
        private readonly PairedPhone older = new PairedPhone(new byte[Link.IdBytes], new byte[32], "Android phone (older app)", 0);

        /// <summary>The current phone runs an app version without encryption.</summary>
        public bool OlderApp { get { return current == older; } }

        private void OnOlderAudio(byte[] buf, int chunksPerPacket, IPEndPoint from)
        {
            int now = Environment.TickCount;
            IPEndPoint to = sender;
            bool stale = current == null || now - lastPacketTick > StaleMs;
            bool same = current == older && to != null && to.Address.Equals(from.Address);
            if (!stale && !same) return;                                  // one phone at a time

            long raw = (long)BitConverter.ToUInt32(buf, 4) * chunksPerPacket;
            // Its port changes and its numbers start over whenever Start is tapped.
            bool restarted = !same || !from.Equals(to) || raw < older.MaxSeq - 1000;
            if (restarted) { buffer.NewSession(); LongestGap = 0; older.MaxSeq = -1; }
            else { LongestGap = Math.Max(LongestGap, now - lastPacketTick); ReportPause(now - lastPacketTick, raw - older.MaxSeq); }
            current = older;
            sender = from;
            older.MaxSeq = Math.Max(older.MaxSeq, raw);
            lastPacketTick = now;
            Packets++;
            Error = null;
            if (chunksPerPacket == 1) buffer.Push(raw, buf, 8, 8 + JitterBuffer.ChunkBytes);
            else
            {
                buffer.Push(raw, buf, 8, -1);
                buffer.Push(raw + 1, buf, 8 + JitterBuffer.ChunkBytes, -1);
            }
        }

        private void OnAudio(byte[] buf, byte[] plain, IPEndPoint from)
        {
            int now = Environment.TickCount;
            PairedPhone phone = Find(buf);
            PairedPhone cur = current;
            bool stale = cur == null || now - lastPacketTick > StaleMs;
            if (phone == null) { strangerTick = now; strangerSeen = true; return; }
            if (cur != null && cur != phone && !stale) return;            // one phone at a time

            long session = BitConverter.ToInt64(buf, 12);
            uint raw = BitConverter.ToUInt32(buf, 20);
            bool lean = buf[3] == '4';
            bool newSession = session > phone.LastSession;
            bool resume = !newSession && (stale || cur != phone);
            // Older sessions, or old packets of an interrupted one, can only be recordings.
            if (session < phone.LastSession || (resume && raw <= phone.MaxSeq)) return;
            if (!phone.Audio.Open(buf, plain)) { Rejected++; return; }

            long seq = raw;
            if (newSession || cur != phone)
            {
                phone.LastSession = session;
                LongestGap = 0;
                buffer.NewSession();
                if (newSession) { phone.MaxSeq = -1; Changed(phone); }
                current = phone;
            }
            // After a pause of the network the buffer simply goes on: what it holds is still good.
            else seq = buffer.Unwrap(raw);

            if (raw + (lean ? 1 : 0) > phone.MaxSeq)
            {
                if (!newSession && cur == phone)
                {
                    LongestGap = Math.Max(LongestGap, now - lastPacketTick);
                    ReportPause(now - lastPacketTick, raw - phone.MaxSeq);
                }
                phone.MaxSeq = raw + (lean ? 1 : 0);
                // Follows the phone when it moves between Wi-Fi and USB.
                if (!from.Equals(sender)) sender = from;
                lastPacketTick = now;
            }
            Packets++;
            Error = null;
            if (lean)
            {
                buffer.Push(seq, plain, 0, -1);
                buffer.Push(seq + 1, plain, JitterBuffer.ChunkBytes, -1);
            }
            else buffer.Push(seq, plain, 0, JitterBuffer.ChunkBytes);
        }

        // Every 10 ms: ask the phone to resend missing packets; every second: tell it we're alive.
        private void NackLoop()
        {
            var seqs = new uint[100];
            int lastKeepAlive = Environment.TickCount - 1000;
            while (running)
            {
                Thread.Sleep(10);
                if (!HeardWithin(1500)) continue;
                int n = buffer.CollectMissing(seqs);
                if (n > 0)
                {
                    var payload = new byte[2 + 4 * n];
                    payload[0] = (byte)n; payload[1] = (byte)(n >> 8);
                    for (int i = 0; i < n; i++) Array.Copy(BitConverter.GetBytes(seqs[i]), 0, payload, 2 + i * 4, 4);
                    SendControl('N', payload);
                }
                if (Environment.TickCount - lastKeepAlive >= 1000)
                {
                    lastKeepAlive = Environment.TickCount;
                    SendControl('K', new byte[0]);
                    // With a long buffer there is time to resend whatever is lost, so the second copy of
                    // everything isn't needed: half the packets, which a struggling Wi-Fi can still carry.
                    if (current != older) SendControl('L', new byte[] { (byte)(buffer.TargetMs >= LeanFromMs ? 1 : 0) });
                }
            }
        }

        private void SendControl(char type, byte[] payload)
        {
            PairedPhone p = current;
            IPEndPoint to = sender;
            Socket s = udp;
            if (p == null || to == null || s == null) return;
            byte[] message = p == older ? Link.Concat(Link.Ascii("PAU" + type), payload)      // "PAUN", "PAUK"
                                        : p.Control.Build(p.LastSession, type, payload);
            try { s.SendTo(message, to); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            running = false;
            if (udp != null) { try { udp.Close(); } catch { } udp = null; }
            if (thread != null) { thread.Join(1000); thread = null; }
            if (nackThread != null) { nackThread.Join(1000); nackThread = null; }
        }
    }
}
