# Audio Bridge

Play your Android phone's audio on a Windows 11 PC over Wi-Fi or a USB cable with low latency.
The audio is sent uncompressed and plays back on the PC exactly as captured.

| Part | What it is | Size |
|------|------------|------|
| `android/` | Native Android app (Java, Android SDK only, no libraries). Captures phone audio with `AudioPlaybackCapture`, or the microphone. Android 10 to 16. | ~45 KB APK |
| `windows/` | Windows receiver (C#, WinForms, built-in .NET Framework 4.8, WinMM output). Doesn't need an installer or runtime. | ~80 KB EXE |

## Download

Get **AudioBridge.apk** and **AudioBridge.exe** from the [latest release](../../releases/tag/latest).
Every push to `main` rebuilds both. The PC app also works with older phone apps.

## Use

1. Run `AudioBridge.exe` on the PC.
2. Install `AudioBridge.apk` on the phone.
3. Connect them in one of two ways:
   - **Wi-Fi:** put both on the same network.
   - **USB cable:** plug in, then on the phone turn on **Settings > Network > Hotspot & tethering > USB tethering**.
     The app's "Use USB cable instead of Wi-Fi" button opens that screen. You don't need USB debugging.
4. In the app, tap **Start streaming**. The first time, the phone and the PC show a six-digit code: if they are the same, confirm on both.
   When Android asks, choose **Entire screen**; only audio is sent.

If the phone doesn't find the PC, especially over USB, click **Allow through Windows Firewall** in the PC app once.
Windows treats USB tethering as a new "Public" network and blocks the app there by default.

## Everyday use

- **Quick Settings tile:** tap "Add a Quick Settings tile" at the bottom of the phone app, then start and stop from the notification shade. Android still shows its capture prompt at every start.
- **Previously connected PCs** are listed under the address in the phone app: tap one to connect, or use its ⋮ menu to forget it.
- **Switching between Wi-Fi and USB:** the stream finds the PC again by itself, usually within a few seconds, without a new prompt.
- **Start with Windows:** tick it in the PC app; it then starts hidden in the tray.
- **Output device:** if the chosen device is unplugged, the PC plays on the default one and moves back when it returns. With no phone streaming, the sound device is released so the PC can go to sleep.
- **Finding the cause of drops:** pauses of over a second are listed in `%APPDATA%\AudioBridge\pauses.log`, with whether the network or the phone caused them.
- **Forget paired phones:** in the tray menu.

## Audio quality

- The audio is 48 kHz / 16-bit stereo PCM, uncompressed (about 1.5 Mbit/s). By comparison, Bluetooth LDAC is lossy, with a maximum of 990 kbit/s, and SBC is lower still.
- **No lost audio:** every packet also carries a copy of the audio from 20 ms earlier. Anything still missing is re-requested from the phone, which keeps the last 10 s, while there's still time before it plays. The PC window shows the counts: repaired, resent, lost and dropouts.
- **No clicks from clock drift:** the phone and PC clocks never run at exactly the same speed. Instead of dropping samples, the PC uses a 64-tap windowed-sinc resampler and adjusts speed by at most ±0.05%, which you can't hear.
- **Clean output:** the PC sends 32-bit float to Windows, from a "Pro Audio" priority thread with a 120 ms device queue.
- Offline test (`tools/sim.cs`): 5% packet loss, Wi-Fi stalls and ±300 ppm clock drift gave 0 dropouts and a noise floor of about −90 dB (the 16-bit limit).
- **Mute phone speaker while streaming** keeps the phone's media volume at 0, also after volume keys are pressed or headphones are connected, and restores it when you stop. The PC still gets full volume, because Android captures the audio before the phone's volume is applied.
- The **Buffer** setting on the PC: **Music, 300 ms** (the default; if the Wi-Fi freezes for longer, it grows by itself up to 4 s, so the same freeze isn't heard twice, and the music goes on where it stopped), Balanced 150 ms, or Low delay 60 ms (for video over USB).
- Apps that opt out of capture stay silent. That includes some DRM video apps and calls. This is an Android restriction.

## Security

- With the current phone app, audio is encrypted (AES-128-CTR with HMAC-SHA256) and only paired phones can play. Changed, forged or replayed packets are dropped in both directions.
- Pairing uses an ECDH P-256 key exchange. The six-digit code shows that nobody sits in between, so do compare it.
- Older phone apps (build 4 and before) still work, but without pairing or encryption. This also means that any device on the same network can play audio on the PC while no other phone is streaming.
- The PC stores the keys encrypted for your Windows account, the phone in the app's private storage.

## Protocol

UDP port **45999**. The packet formats are described at the top of `windows/Link.cs`. Audio packets carry 2.5 ms of PCM plus a copy of the audio from 20 ms earlier.

## Tests

- `tools\test.bat` builds the test tools, then runs the link self-test (pairing, encryption, forged and replayed packets, packet loss, address changes, restarts) and the audio quality simulation.
- `tools\out\linktest.exe phone [ip] [seconds] [loss%]` acts as a phone and plays a tone on the PC app.
- On GitHub, `tools/InteropPhone.java` also runs the phone app's own networking code against the PC app's code.

## Build it yourself

- Windows: run `windows\build.bat`. It uses the C# compiler that ships with Windows.
- Android: run `android/build.sh`. It needs JDK 17 and an Android SDK with `platforms;android-36` and build-tools. It doesn't use Gradle.
  The APK is signed with `android/signing.p12` (password `audiobridge`), so newer builds install over older ones.
