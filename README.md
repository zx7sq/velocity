<img src="Assets/velocity.svg" width="88" alt="Velocity logo">

# Velocity

**Very early prototype · Windows x64 · v0.1.0-alpha.4**

Velocity is a free, unofficial Windows client for GeForce NOW. Its goal is **crisper gameplay and higher displayed FPS on lower-end PCs**, even on the free plan.

NVIDIA runs the game in the cloud. On your PC, Velocity can sharpen the video and predict extra frames to make motion look smoother. Those extra frames don’t increase the game’s own FPS or how often it responds to input.

**Fortnite is the first test game.** It’s currently the only game connected to Velocity’s custom streamer. You can add other games to the launcher and open them in the official client.

Expect bugs, visual artifacts and occasional connection failures. Performance on lower-end PCs is still being tested. Free-plan queues, ads and session limits still apply.

## Minimum PC requirements

These are practical starting points for 720p. The lowest working hardware has not been tested.

| Component | Starting point |
| --- | --- |
| OS | Windows 10 or 11, 64-bit |
| CPU | x64 processor supporting x86-64-v3, including AVX2, BMI2 and FMA |
| Memory | 4 GB RAM suggested |
| Graphics | Direct3D 11, feature level 11.0, with H.264 playback support. Hardware video decoding recommended |
| Runtime | [.NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) |
| Internet | Stable connection with room for the 15 Mbps 720p profile. The 1080p profiles request 25 or 40 Mbps |
| Account | GeForce NOW with the NVIDIA provider. For the current test, link Epic Games and add Fortnite to your library |

## Try it

1. Download the Windows x64 ZIP from [the latest prototype releases](https://github.com/zx7sq/velocity/releases). Extract the entire ZIP. The prototype is unsigned.
2. Open **Velocity.exe**, choose **Fortnite**, then select **Play with Velocity** and **Connect and play**.
3. Approve the matching device code on NVIDIA’s website. The device may appear as OpenNOW. Leave the launcher open during the queue and ads.
4. Press **F11** to switch fullscreen, **F8** to release or capture the pointer, and **Ctrl+Shift+Q** to end the stream.

On a lower-end PC, try 720p with sharpening on and frame generation off first. Then enable frame generation and compare motion and input feel in the same scene. A display above 60 Hz can show more than 60 distinct frames per second.

## What to test

Alpha 4 shows an animated loading panel with queue position and elapsed time. The wait estimate appears after the queue moves and is based on observed progress. The bar fills gradually and only reaches the end when the service confirms the seat is ready.

Alpha 3 shortens the path to requesting a seat. Clean launches use the checks already performed by the session service. Interrupted launches and server conflicts still trigger session discovery. Velocity checks more frequently for a short time near the front of the queue and uses the latest confirmed ad response. NVIDIA controls queue order and server availability.

Alpha 2 lets queued input wake the Windows network worker during an idle receive. It also cuts repeated mouse and window checks and skips frame predictions too close to a real frame. Compare the same scene and settings between versions. The local input benchmark measures only the wait inside the client. Network delay, cloud rendering and display time still affect how the game feels.

- **Input and video** — Try fullscreen, mouse confinement and optional Windows priority for outgoing traffic. Priority depends on network support.
- **Sharper video** — Toggle sharpening independently. Compare the same location in game with the same stream settings.
- **Frame generation** — An experimental local shader predicts extra frames from recent video. It can cause artifacts or add delay. For a low-latency baseline, switch it off. This is a custom effect, separate from NVIDIA DLSS.
- **FPS counter** — The in-game counter separates real and generated presentations. A positive generated rate means the renderer submitted extra frames. Your monitor may display fewer. The cloud stream still targets 60 FPS.

## Privacy and feedback

Velocity stores preferences, local test history, the last frame summary and diagnostics under `%LOCALAPPDATA%\Velocity`. Optional saved sign-in uses Windows credential storage. Use **Sign out** on shared PCs. Never post sign-in codes, session links, raw logs or your account files in issues. Describe the problem, stream profile and steps to reproduce it.

## Build from source

Use Windows x64 with the .NET 10 SDK, Rust MSVC (tested with 1.98.1), CMake, a Windows SDK and Visual Studio C++ build tools. Clone to a short path like `C:\src\velocity` to avoid Windows path limits in the audio build. Run these commands in PowerShell from the repo root.

```powershell
cargo build --release --locked --manifest-path Engine/native/opennow-streamer/Cargo.toml -p opennow-streamer
cargo build --release --locked --manifest-path Engine/native/opennow-core/Cargo.toml --bin opennow-core
dotnet publish Velocity.csproj -c Release -o publish
.\publish\Velocity.exe --smoke-test
```

Velocity uses a modified OpenNOW session service and streamer, plus WPF UI. See the [OpenNOW license](Engine/LICENSE) and [engine notices](Engine/Engine-Notices.txt). Velocity is independent of NVIDIA and Epic Games. No game files are included.
