using System;

namespace AudioBridge
{
    /// <summary>
    /// Look-ahead peak limiter so volume above 100% gets louder without crackling.
    /// It sees each peak 2.7 ms early and turns the level down smoothly before it arrives, so the
    /// output never passes the ceiling. While nothing exceeds the ceiling, samples pass through
    /// bit-exact (only delayed by 2.7 ms).
    /// </summary>
    internal sealed class Limiter
    {
        private const int Look = 128;                       // frames of look-ahead at 48 kHz
        private const float Release = 1f / (0.15f * 48000); // recovers over about 150 ms

        private readonly float[] delay = new float[Look * 2];
        private readonly float[] need = new float[Look];    // gain each queued frame needs
        private readonly float[] box = new float[Look];     // smoothing window
        private int at;
        private int sinceLimited = Look * 2;                // frames since any gain below 1 was in play
        private float envelope = 1f;

        public Limiter()
        {
            for (int i = 0; i < Look; i++) { need[i] = 1f; box[i] = 1f; }
        }

        public void Process(float[] buf, int frames, float ceiling)
        {
            for (int i = 0; i < frames; i++)
            {
                float l = buf[i * 2], r = buf[i * 2 + 1];
                float peak = Math.Max(Math.Abs(l), Math.Abs(r));
                float g = peak > ceiling ? ceiling / peak : 1f;
                need[at] = g;

                float gain = 1f;
                if (g < 1f) sinceLimited = 0;
                else if (sinceLimited < Look * 2) sinceLimited++;
                if (sinceLimited < Look * 2 || envelope < 1f)
                {
                    float min = 1f;
                    for (int k = 0; k < Look; k++) if (need[k] < min) min = need[k];
                    envelope += (1f - envelope) * Release;
                    if (envelope > 0.99999f) envelope = 1f;
                    if (min < envelope) envelope = min;
                    box[at] = envelope;
                    // Every window entry already allows for the frame leaving the delay line, so
                    // their average can't let it through too loud.
                    float sum = 0;
                    for (int k = 0; k < Look; k++) sum += box[k];
                    gain = sum / Look;
                    if (envelope < 1f) sinceLimited = Math.Min(sinceLimited, Look);
                }
                else box[at] = 1f;

                delay[at * 2] = l; delay[at * 2 + 1] = r;
                at = at + 1 == Look ? 0 : at + 1;
                buf[i * 2] = delay[at * 2] * gain;          // the oldest frame, Look - 1 frames ago
                buf[i * 2 + 1] = delay[at * 2 + 1] * gain;
            }
        }
    }
}
