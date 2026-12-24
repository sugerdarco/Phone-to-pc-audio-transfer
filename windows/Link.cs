// Pairing and encryption shared by the receiver and the test tools.
// The phone side is android/src/com/phonetopc/audiobridge/Link.java and Pairing.java; keep them in step.
//
// Audio  phone -> PC   "PAU3" | phoneId 8 | session 8 | seq 4 | AES-128-CTR(chunk[seq] + chunk[seq-8]) 960 | mac 16
//                      CTR start block = session | seq | 00000000 (big-endian block counter)
//                "PAU4" is the same with chunk[seq] + chunk[seq+1] and start block session | seq | 01000000
// Control PC -> phone  "PAC3" | session 8 | counter 8 | type 1 | payload | mac 16
//                      type K = keep-alive, N = resend request (count 2, seq 4 each), L = send PAU4 (1) or PAU3 (0)
// Search phone -> PC   "PAUD3" | phoneId 8      PC -> phone  "PAUI" | pcId 8 | paired 1 | computer name
//
// Pairing (Bluetooth-style numeric comparison: ECDH P-256, the PC commits to its nonce first, both
// sides show the same 6 digits, and the user confirms on both):
//   phone "PAP1" | phoneId 8 | phonePub 65 | name      PC "PAP2" | pcId 8 | pcPub 65 | SHA256(commit) 32 | name
//   phone "PAP3" | phoneId 8 | phoneNonce 16           PC "PAP4" | phoneId 8 | pcNonce 16
//   phone "PAP5" | phoneId 8 | mac("phone ok") 16      PC "PAP6" | status 1 | mac("pc status" + status) 16
// Integers are little-endian. Macs are HMAC-SHA256 cut to 16 bytes.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AudioBridge
{
    internal static class Link
    {
        public const int IdBytes = 8, PubBytes = 65, NonceBytes = 16, MacBytes = 16;
        public const int HeaderBytes = 24;
        public const int PlainBytes = 2 * JitterBuffer.ChunkBytes;
        public const int AudioBytes = HeaderBytes + PlainBytes + MacBytes;   // 1000

        public static byte[] Random(int n)
        {
            var b = new byte[n];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            return b;
        }

        public static byte[] Concat(params byte[][] parts)
        {
            var ms = new MemoryStream();
            foreach (byte[] p in parts) ms.Write(p, 0, p.Length);
            return ms.ToArray();
        }

        public static byte[] Slice(byte[] b, int offset, int count)
        {
            var r = new byte[count];
            Array.Copy(b, offset, r, 0, count);
            return r;
        }

        public static byte[] Ascii(string s) { return Encoding.ASCII.GetBytes(s); }

        public static bool IsMagic(byte[] b, int n, string magic)
        {
            if (n < magic.Length) return false;
            for (int i = 0; i < magic.Length; i++) if (b[i] != magic[i]) return false;
            return true;
        }

        public static byte[] Sha256(params byte[][] parts)
        {
            using (var h = SHA256.Create()) return h.ComputeHash(Concat(parts));
        }

        /// <summary>HMAC-SHA256 of label and data, cut to n bytes.</summary>
        public static byte[] Derive(byte[] key, string label, byte[] data, int n)
        {
            using (var h = new HMACSHA256(key)) return Slice(h.ComputeHash(Concat(Ascii(label), data)), 0, n);
        }

        /// <summary>Compares without leaking where the first difference is.</summary>
        public static bool SameBytes(byte[] a, int ao, byte[] b, int bo, int n)
        {
            int diff = 0;
            for (int i = 0; i < n; i++) diff |= a[ao + i] ^ b[bo + i];
            return diff == 0;
        }

        // ---- ECDH P-256 with raw uncompressed points (04 | X | Y) ----

        public static byte[] PublicPoint(ECDiffieHellman key)
        {
            ECParameters p = key.ExportParameters(false);
            return Concat(new byte[] { 4 }, p.Q.X, p.Q.Y);
        }

        /// <summary>SHA256(shared X | transcript). Throws if the peer's point isn't on the curve.</summary>
        public static byte[] SharedKey(ECDiffieHellman mine, byte[] peerPoint, byte[] transcript)
        {
            if (peerPoint.Length != PubBytes || peerPoint[0] != 4) throw new CryptographicException("bad public key");
            var p = new ECParameters();
            p.Curve = ECCurve.NamedCurves.nistP256;
            p.Q.X = Slice(peerPoint, 1, 32);
            p.Q.Y = Slice(peerPoint, 33, 32);
            using (ECDiffieHellman peer = ECDiffieHellman.Create(p))
            using (ECDiffieHellmanPublicKey pub = peer.PublicKey)
                return mine.DeriveKeyFromHash(pub, HashAlgorithmName.SHA256, null, transcript);
        }

        public static byte[] Commit(byte[] pcPub, byte[] phonePub, byte[] pcNonce)
        {
            return Sha256(Ascii("AudioBridge commit"), pcPub, phonePub, pcNonce);
        }

        public static byte[] Transcript(byte[] phoneId, byte[] pcId, byte[] phonePub, byte[] pcPub, byte[] phoneNonce, byte[] pcNonce)
        {
            return Sha256(Ascii("AudioBridge pair"), phoneId, pcId, phonePub, pcPub, phoneNonce, pcNonce);
        }

        /// <summary>The six digits both screens show, e.g. "482 913".</summary>
        public static string Code(byte[] transcript)
        {
            byte[] h = Sha256(Ascii("AudioBridge code"), transcript);
            uint v = ((uint)h[0] << 24 | (uint)h[1] << 16 | (uint)h[2] << 8 | h[3]) % 1000000;
            string s = v.ToString("D6");
            return s.Substring(0, 3) + " " + s.Substring(3);
        }
    }

    /// <summary>AES-CTR + HMAC for one paired phone's audio packets. Not thread-safe.</summary>
    internal sealed class AudioCipher
    {
        private const int Blocks = Link.PlainBytes / 16;
        private readonly ICryptoTransform aes;
        private readonly HMACSHA256 mac;
        private readonly byte[] counters = new byte[Blocks * 16];
        private readonly byte[] keystream = new byte[Blocks * 16];

        public AudioCipher(byte[] master)
        {
            var a = new AesCryptoServiceProvider();
            a.Mode = CipherMode.ECB;           // only used to make the CTR keystream
            a.Padding = PaddingMode.None;
            a.Key = Link.Derive(master, "audio key", new byte[0], 16);
            aes = a.CreateEncryptor();
            mac = new HMACSHA256(Link.Derive(master, "audio mac", new byte[0], 32));
        }

        private void Xor(byte[] packet, byte[] src, int so, byte[] dst, int dof)
        {
            for (int b = 0; b < Blocks; b++)
            {
                Array.Copy(packet, 12, counters, b * 16, 12);      // session | seq
                counters[b * 16 + 12] = (byte)(packet[3] == '4' ? 1 : 0);     // PAU3 and PAU4 must never share a keystream
                counters[b * 16 + 14] = (byte)(b >> 8);
                counters[b * 16 + 15] = (byte)b;
            }
            aes.TransformBlock(counters, 0, counters.Length, keystream, 0);
            for (int i = 0; i < Link.PlainBytes; i++) dst[dof + i] = (byte)(src[so + i] ^ keystream[i]);
        }

        /// <summary>Checks the packet and decrypts its audio into plain. False = forged or damaged.</summary>
        public bool Open(byte[] packet, byte[] plain)
        {
            const int end = Link.HeaderBytes + Link.PlainBytes;
            byte[] h = mac.ComputeHash(packet, 0, end);
            if (!Link.SameBytes(h, 0, packet, end, Link.MacBytes)) return false;
            Xor(packet, packet, Link.HeaderBytes, plain, 0);
            return true;
        }

        /// <summary>Builds a packet the way the phone does (used by the test tools).</summary>
        public byte[] Seal(byte[] phoneId, long session, uint seq, byte[] plain, bool lean)
        {
            var p = new byte[Link.AudioBytes];
            Link.Ascii(lean ? "PAU4" : "PAU3").CopyTo(p, 0);
            phoneId.CopyTo(p, 4);
            BitConverter.GetBytes(session).CopyTo(p, 12);
            BitConverter.GetBytes(seq).CopyTo(p, 20);
            Xor(p, plain, 0, p, Link.HeaderBytes);
            const int end = Link.HeaderBytes + Link.PlainBytes;
            Array.Copy(mac.ComputeHash(p, 0, end), 0, p, end, Link.MacBytes);
            return p;
        }
    }

    /// <summary>Signs PC -> phone messages. The counter only ever grows, so recorded messages can't be replayed.</summary>
    internal sealed class ControlSigner
    {
        private readonly HMACSHA256 mac;
        private long counter;

        public ControlSigner(byte[] master) { mac = new HMACSHA256(Link.Derive(master, "control mac", new byte[0], 32)); }

        public byte[] Build(long session, char type, byte[] payload)
        {
            lock (mac)
            {
                counter = Math.Max(counter + 1, DateTime.UtcNow.Ticks);   // keeps growing across restarts of this app
                byte[] body = Link.Concat(Link.Ascii("PAC3"), BitConverter.GetBytes(session), BitConverter.GetBytes(counter),
                                          new byte[] { (byte)type }, payload);
                return Link.Concat(body, Link.Slice(mac.ComputeHash(body), 0, Link.MacBytes));
            }
        }
    }

    /// <summary>A phone the user has allowed, with the key agreed during pairing.</summary>
    internal sealed class PairedPhone
    {
        public readonly byte[] Id;
        public readonly byte[] Key;
        public readonly string Name;
        public long LastSession;            // sessions only grow; older ones are recordings
        public long MaxSeq = -1;            // newest packet of LastSession
        public readonly AudioCipher Audio;
        public readonly ControlSigner Control;

        public PairedPhone(byte[] id, byte[] key, string name, long lastSession)
        {
            Id = id; Key = key; Name = name; LastSession = lastSession;
            Audio = new AudioCipher(key);
            Control = new ControlSigner(key);
        }

        public ulong IdNumber { get { return BitConverter.ToUInt64(Id, 0); } }
    }

    /// <summary>One pairing attempt, shown to the user as a dialog with the six-digit code.</summary>
    internal sealed class PairingRequest
    {
        public const int Pending = 0, Allowed = 1, Rejected = 2;

        public string PhoneName;
        public string Code;                 // set once both nonces are known
        public volatile int Decision = Pending;  // set by the user
        public volatile bool PhoneConfirmed;
        public volatile bool Completed;
        public volatile int LastSeen;       // Environment.TickCount of the phone's last message

        internal byte[] PhoneId, PhonePub, PhoneNonce, PcPub, PcNonce, Master, Reply2;
        internal ECDiffieHellman Key;

        /// <summary>The phone went away (closed the app or cancelled).</summary>
        public bool Expired { get { return Environment.TickCount - LastSeen > 6000; } }
    }

    /// <summary>PC side of pairing. Handle() runs on the network thread; events fire there too.</summary>
    internal sealed class PairingHost
    {
        private const int QuietAfterRejectMs = 10000;
        private readonly byte[] pcId;
        private readonly byte[] pcName;
        private PairingRequest current;
        private int rejectedTick;
        private bool rejected;

        public event Action<PairingRequest> Requested;
        public event Action<PairedPhone> Paired;

        public PairingHost(byte[] pcId, string pcName)
        {
            this.pcId = pcId;
            this.pcName = Encoding.UTF8.GetBytes(pcName);
        }

        /// <summary>Returns the reply to send, or null to stay silent.</summary>
        public byte[] Handle(byte[] b, int n)
        {
            if (n < 4 + Link.IdBytes) return null;
            byte[] id = Link.Slice(b, 4, Link.IdBytes);
            switch ((char)b[3])
            {
                case '1': return Begin(b, n, id);
                case '3': return Reveal(b, n, id);
                case '5': return Confirm(b, n, id);
                default: return null;
            }
        }

        private byte[] Begin(byte[] b, int n, byte[] id)
        {
            const int nameAt = 4 + Link.IdBytes + Link.PubBytes;
            if (n < nameAt) return null;
            byte[] pub = Link.Slice(b, 4 + Link.IdBytes, Link.PubBytes);
            PairingRequest cur = current;
            if (cur != null && Same(cur.PhoneId, id) && Same(cur.PhonePub, pub)) { cur.LastSeen = Environment.TickCount; return cur.Reply2; }
            if (cur != null && !cur.Completed && cur.Decision != PairingRequest.Rejected && !cur.Expired) return null; // one at a time
            if (rejected && Environment.TickCount - rejectedTick < QuietAfterRejectMs) return null;
            rejected = false;

            var r = new PairingRequest();
            r.PhoneId = id;
            r.PhonePub = pub;
            r.PhoneName = CleanName(Encoding.UTF8.GetString(b, nameAt, Math.Min(n - nameAt, 60)));
            r.Key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            r.PcPub = Link.PublicPoint(r.Key);
            r.PcNonce = Link.Random(Link.NonceBytes);
            r.Reply2 = Link.Concat(Link.Ascii("PAP2"), pcId, r.PcPub, Link.Commit(r.PcPub, pub, r.PcNonce), pcName);
            r.LastSeen = Environment.TickCount;
            current = r;
            return r.Reply2;
        }

        private byte[] Reveal(byte[] b, int n, byte[] id)
        {
            PairingRequest r = current;
            if (r == null || !Same(r.PhoneId, id) || n != 4 + Link.IdBytes + Link.NonceBytes) return null;
            byte[] nonce = Link.Slice(b, 4 + Link.IdBytes, Link.NonceBytes);
            if (r.PhoneNonce == null)
            {
                byte[] t = Link.Transcript(id, pcId, r.PhonePub, r.PcPub, nonce, r.PcNonce);
                try { r.Master = Link.SharedKey(r.Key, r.PhonePub, t); }
                catch (CryptographicException) { current = null; return null; }
                finally { r.Key.Dispose(); }
                r.PhoneNonce = nonce;
                r.Code = Link.Code(t);
                r.LastSeen = Environment.TickCount;
                Action<PairingRequest> ev = Requested;
                if (ev != null) ev(r);
            }
            else if (!Same(r.PhoneNonce, nonce)) return null;
            r.LastSeen = Environment.TickCount;
            if (r.Decision == PairingRequest.Rejected) return Status(r);
            return Link.Concat(Link.Ascii("PAP4"), id, r.PcNonce);
        }

        private byte[] Confirm(byte[] b, int n, byte[] id)
        {
            PairingRequest r = current;
            if (r == null || r.Master == null || !Same(r.PhoneId, id) || n != 4 + Link.IdBytes + Link.MacBytes) return null;
            byte[] want = Link.Derive(r.Master, "phone ok", new byte[0], Link.MacBytes);
            if (!Link.SameBytes(want, 0, b, 4 + Link.IdBytes, Link.MacBytes)) return null;
            r.LastSeen = Environment.TickCount;
            r.PhoneConfirmed = true;
            if (r.Decision == PairingRequest.Allowed && !r.Completed)
            {
                r.Completed = true;
                Action<PairedPhone> ev = Paired;
                if (ev != null) ev(new PairedPhone(r.PhoneId, r.Master, r.PhoneName, 0));
            }
            return Status(r);
        }

        private byte[] Status(PairingRequest r)
        {
            byte s = (byte)r.Decision;
            if (s == PairingRequest.Rejected && !rejected) { rejected = true; rejectedTick = Environment.TickCount; }
            return Link.Concat(Link.Ascii("PAP6"), new byte[] { s },
                               Link.Derive(r.Master, "pc status", new byte[] { s }, Link.MacBytes));
        }

        private static bool Same(byte[] a, byte[] b) { return a.Length == b.Length && Link.SameBytes(a, 0, b, 0, a.Length); }

        private static string CleanName(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) if (!char.IsControl(c)) sb.Append(c);
            string t = sb.ToString().Trim();
            if (t.Length > 40) t = t.Substring(0, 40);
            return t.Length == 0 ? "Android phone" : t;
        }
    }
}
