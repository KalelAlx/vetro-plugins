# Ambilight Studio

Samples TV picture colors and sends them to a configured WLED controller over DDP (UDP 4048). Configure the controller's private IPv4 address under Connections. Supported ranges are 10.0.0.0/8, 172.16.0.0/12 and 192.168.0.0/16. The default strip count is 538. Full-picture capture depends on firmware and input mode. The color sampler can provide lower resolution fallback.

## Settings and live output

Lighting and the setup review show live strip output. Capture, Color, Strip and Connections show illustrations inside the same TV frame. Color and Strip switch to live output during calibration. TV audio shows live band levels. It maps 48 output samples around the screen using the saved edge counts, starting corner, direction and offset. Paused or unavailable output clears the colors. Use Advanced → Capture diagnostics for capture rates, audio levels and clipping. On Strip, select Calibrate to test draft wiring until you stop the test or leave the tab. On Connections, Test connection checks the entered address without saving it. Reset edits on either tab restores its saved values and leaves the Home Assistant toggle alone.

## Guided setup

The panel opens Guided setup automatically on a fresh install. Existing installations keep their settings and can launch it from the header. Find or enter the WLED address, confirm the wiring and LED counts, and compare the automatic edge test with the front-view diagram in Map your strip. Changes to corner, direction, offset, counts and enabled sides preview live without saving. Facing the TV, look for red at the top, green on the right, blue on the bottom and yellow on the left. Disabled edges stay dark. Leaving the step or hiding the panel stops the test. If the panel disconnects, the pattern expires within 15 seconds of the last refresh.

Choose lighting and follow the picture or sound steps for that mode. Screen sync shows capture mode and active zones. Combined mode adds bass, mid and treble meters. TV audio sync shows only the meters. Audio previews refresh about four times per second, and picture-only previews refresh once per second. The sound meters show live TV audio levels. Color calibration starts on the strip when you enter the step. The diagram shows the expected LED order. Move from white balance to gamma and, when available, HDR reference white. The TV graphic keeps the live output around the edges while the center shows the reference target. Leaving the step or hiding the panel stops the pattern. The helper expires it after 15 seconds without a refresh. Review shows the latest 48 output samples around the TV using your wiring order. Continue saves each step. Back or Exit discards unsaved edits on the current step. Finish or Exit dismisses automatic setup for this installation.

## Strip calibration

With output running, open Advanced → Color → Calibrate strip. Check red, green and blue separately, balance white using RGB gains, and compare six gray bands for gamma. In picture modes, check the warm peach saturation target. Use the target selector to revisit any test. The graphic is a visual reference. The strip uses the draft RGB gains, gamma and saturation with saved brightness and black cutoff. Each step expires after 15 seconds. Finish or timeout keeps edits in the panel until Apply settings. Cancel restores the starting draft. No calibration data is written to WLED.

**HDR reference white** is the final step when full-picture or Hybrid capture is selected and HDR decoding is enabled or automatic. The six neutral HDR10 samples represent 25, 50, 100, 203, 400 and 1000 nits before tone mapping. The numbered panel is a guide. Judge the strip, raise reference white for more highlight separation or lower it for brighter midtones. Adjust the same slider under Advanced → Color outside calibration. HDR decoding remains under Capture. This adjusts LED tone mapping only and does not change the TV's HDR settings.

Capture diagnostics counts samples at 255 in the 48-point output preview. This indicates possible clipping, including intentionally bright colors. It cannot measure physical brightness or WLED power limiting. HDR processing decodes PQ per channel and maps the primaries in linear light. Gain correction compresses highlights together. Color-aware average rejects an isolated color when three samples agree.

## Lighting profiles

Choose a profile under Lighting in either screen mode, then apply settings. Profiles leave master brightness, calibration, capture and connections unchanged. Choose Custom to reveal blending, minimum glow and smoothing, starting with the current values. Brightness stays available for every profile. Your applied values survive restarts.

| Profile | Smoothing | Color blending | Minimum glow |
| --- | ---: | ---: | ---: |
| Standard | 125 ms | 0% | 0% |
| Gaming | 40 ms | 0% | 0% |
| Cinema | 300 ms | 32% | 4% |
| Zen | 850 ms | 60% | 12% |

Blending softens adjacent colors around corners. At 100% it averages all enabled LEDs after calibration. Minimum glow adds calibrated neutral light in dark areas. Set it to zero for true black. With either slider active, smoothing also covers audio accents. Existing Zen settings migrate to these three sliders.

## Home Assistant MQTT controls

Connect Vetro to your broker under Home Assistant in the TV dashboard and enable MQTT discovery in Home Assistant. In Ambilight Studio, turn on **Advanced → Connections → Home Assistant MQTT controls** and apply settings. Look under the Vetro TV device for **Ambilight Start**, **Ambilight Stop** and **Ambilight Restart**. The buttons run the same actions as the panel. Stop leaves the shard and command listener running. Restart restarts capture only. Check Advanced capture diagnostics for the MQTT connection state.

**Ambilight Sync** controls the outgoing LED stream independently of capture. OFF stops DDP and DNRGB packets, including calibration patterns. WLED exits realtime mode after its configured timeout and can resume a local effect. ON resumes sending from a running helper. It does not start stopped capture or change WLED power. Sync defaults to on and survives restarts. Use Pause output or Resume output beside the capture buttons for immediate control without applying pending settings.

Home Assistant discovers the three buttons, one switch, three selectors and six number controls. The base topic is `<Vetro prefix>/<Vetro identity>/ambilight`. Publish commands without retention to `<base>/set`. A retained JSON snapshot at `<base>/state` reports the saved settings. Availability at `<base>/availability` describes the MQTT connection. Selectors accept either the displayed option or its internal key.

| Control | Example payload | Range or options |
| --- | --- | --- |
| Sync | `sync=OFF` | ON, OFF |
| Capture buttons | `restart` | start, stop, restart |
| Lighting mode | `mode=screen-audio` | screen, screen-audio, tv-audio |
| Capture source | `source=hybrid` | auto, hybrid, sampler |
| Audio profile | `audio_profile=music` | impact, balanced, music, custom |
| Brightness | `brightness=70` | 0–100% |
| Saturation | `saturation=115` | 0–200% |
| Smoothing | `smoothing=300` | 0–3000 ms |
| Color blending | `blend=35` | 0–100% |
| Minimum glow | `glow=10` | 0–100% |
| Audio intensity | `audio_intensity=45` | 0–100% in combined mode |

Only trusted clients should publish commands. The client ignores retained replays and duplicate deliveries. Capture buttons have a 500 ms cooldown and ignore presses during another capture action. Setting changes use the panel's serialized validation and save path. Changing the lighting mode or source may reconfigure capture. Use Sync for output-only automation.

If buttons are turned off while the broker is unreachable, the running plugin retries removal every 10 seconds without handling commands. After a plugin restart, cleanup resumes when Vetro has the matching broker and device configured. Only a fingerprint is stored. Keep the plugin installed until cleanup finishes.

Vetro's shard API does not expose its MQTT connection. This optional integration depends on Vetro's installed service modules at `/opt/usr/apps/vetrotvapp/res/wgt/service/`. It opens a separate client using the TV’s saved broker and TLS settings with its own client ID. Credentials are never copied into shard settings. A Vetro update that moves or changes those modules could require an adapter update. Capture remains available without MQTT.

## Picture capture

Full picture uses the native frame returned by the TV. The WLED stream target controls output pacing independently of the capture rate.

The 0.9.5 three-mode run on the QN55QN85BAFXZC verified the 16-region fallback for picture sync and PCM input from the verified Samsung playback dump in both audio modes. Native capture was unavailable in that run (rc=-2), and the reviewer separately observed rc=-1. Earlier dashboard checks saw native frames on this model under different conditions. See the [per-mode observations and ALSA listings](../../tests/manual/wled-screen-sync-qn85b.md). Game Mode and source switching can make full-picture capture unavailable.

On the same TV, a 0.9.6 follow-up observed native 960 × 540 capture. The owner reports that full-picture capture works mainly on external inputs and switches to the TV color sampler on the Tizen Home screen and in built-in apps. The live status did not identify the active input during the follow-up.

The owner reported that all three modes worked on 0.9.10. DRM protected playback fell back to the TV color sampler. If full-picture capture returned `rc=-4` or became stuck, toggling Game Mode on and back off or restarting the TV restored capture. See the [0.9.10 manual results](../../tests/manual/wled-screen-sync-qn85b.md#0910-owner-mode-check-on-qn55qn85bafxzc).


Advanced → Capture → Capture mode → **Hybrid** combines the full picture with two simultaneous TV sampler slots. It alternates opposite edges, using active-picture insets. Between native updates, small changes are ignored. Isolated changes taper around the edge midpoint. Agreement across three edges gradually widens corrections. Large flashes defer to the native image. On a major native transition, Hybrid discards mixed sweeps and takes a new sampler reference before correcting again. Each correction is bounded and relative to the last native picture. One color per side requires agreement to preserve uniformity. Diagnostics count complete edge sweeps and corrections since activation. Hybrid delays polling briefly after a changed native frame. It uses native capture alone if the sampler is unavailable and retains the normal sampler fallback on native failures. Full picture with fallback remains the default.

Advanced → Capture → **Interleave sampler zones** reads opposite edges in pairs by default. Turn it off for clockwise sampling. Black-bar detection reuses fresh edge samples on uncropped edges. Uniformly dark edges trigger deeper checks. Ambiguous readings and existing crops still get dedicated probes. After the initial sweep, a two-slot TV updates at least one zone on each edge in two batches. This changes the order of updates without increasing complete sweeps per second.

Under Advanced → Capture, **Sampler speed** controls the wait after positioning the TV sampler, including during automatic fallback. Adaptive establishes a settled reference, then samples at 16 ms and rereads suspicious changes before publishing. Two mismatches trigger a stable wait for 128 batches before retrying fast sampling. Stable waits at least 33 ms. Adaptive also uses that stable wait for border probes and Hybrid edge checks. Compatible uses the TV delay (20 ms on the tested TV). Fast caps it at 16 ms and Experimental at 12 ms. Neither slows down a faster TV. Use Adaptive for a balance of speed and stability, or Stable if colors jump on a still image. Shorter waits can return the previous position’s color.

Full picture uses the native frame returned by the TV. The WLED stream target controls output pacing independently of the capture rate.

The TV color sampler checks three Samsung API families in order: `ppi_ve`, `ve`, then `cs_ve`. It uses the first family that exports all three required functions and shows it as **sampler API** in Capture statistics.

- `ppi_ve`: Ambilight Studio 0.9.13 sent the correct colors on the Samsung S92C (QE77S92CATXXH). [Issue #61 test results](https://github.com/andrearicci93/vetro-plugins/issues/61#issuecomment-7568287392)
- `ve`: Verified by TizenAmbilight on a 2023 Samsung S90C running Tizen 8. [TizenAmbilight 1.0.2 release notes](https://github.com/RitwickVerma/TizenAmbilight/blob/master/CHANGELOG.md)
- `cs_ve`: Ambilight Studio 0.9.13 verified sampler-only capture and automatic fallback on the Samsung QN85B (QN55QN85BAFXZC).

## Dashboard and discovery

Find WLED controllers sends one local mDNS query for the WLED service. Selecting a discovered controller connects immediately. For manual IPv4 entry, use Apply. Reset defaults preserves the connected controller and strip layout. Manual IPv4 entry works when multicast is unavailable. Discovery was verified on a LAN with two controllers.

The strip monitor shows 48 samples from outgoing DDP packets in physical LED order. It refreshes once per second and clears stale output. It shows the transmitted colors, without feedback from the LEDs. Capture diagnostics show scan rate, observed changes, active zones and crop insets.

Color accent picks the depth sample with the strongest chroma. Highlight picks the highest luma. With the fallback sampler, both choose among measured spots on each side (four-spot mode has only one choice per side). One color per side averages each entire edge. For one color across the strip, set blending to 100%. For outer-edge sampling, set depth to 0 px.

## Output and strip layout

Simple view provides daily lighting controls and controller discovery. Advanced groups picture and sampler options in Capture, calibration in Color, physical wiring in Strip, and WLED transport and MQTT in Connections. Reset affects only the current tab in Advanced or visible lighting and audio controls in Simple. Apply to save. Advanced view adds capture diagnostics and per-side LED counts and switches. Output supports 1–4096 RGB pixels over DDP or WLED DNRGB. Screen sync samples up to 538 zones. LED brightness scales the outgoing RGB values locally, preserving the controller's brightness and segment settings. Before changing power, the shard checks the WLED information response. If the controller needs powering on, it saves the prior power state in Vetro config before sending the command. It prepares a replacement controller before restoring the old one. A shard stop restores the current controller's power state and failed restores stay pending.

## Audio response

TV audio sync and Screen + TV audio share a stereo PCM reader. It measures loudness and three frequency bands every 10 ms. Bass emphasizes the low end below about 115 Hz. The source gain adapts over several seconds and holds during silence. Sensitivity controls the resulting levels, and Audio response smoothing controls their rise and decay.

Each audio profile remembers its own effect. Custom exposes detector style, accent threshold, sensitivity and response time. The accent threshold sets the rise above the recent sound level needed to register a hit. Screen + TV audio has a separate Profile effect for each profile, defaulting to Picture intensity only.

- **Balanced** follows the full-range level for speech and general viewing.
- **Music** combines sustained loudness with short accents from rises in full-range and bass energy. The center pulse can expand on a drum hit during an already loud passage.
- **Impact** responds to new hits and decays on a steady sound. Beat flash uses the onset detector in all three profiles.

Center pulse expands radially from the center of the picture. Each LED is placed on the TV rectangle using its edge and its index on that edge. Opposite edge counts estimate width and height assuming equal LED spacing. A missing axis uses a 16∶9 estimate. In Spectrum, bass, midrange and treble each set a radius from that same center. The illuminated area grows and recedes with the bands. Bass wave follows low frequencies around the perimeter, Beat flash lights on attacks, and Ambient uses a slower moving glow. Audio-only output uses blue, teal and cool white. At full combined intensity, Screen + TV audio shows the sampled picture colors only inside the reaction. Outside it the LEDs go dark, with a soft fade at the boundary. Mode transitions blend the brightness multiplier on the current picture. Combined audio intensity at zero gives the original picture output.

In Screen + TV audio, choose **Picture intensity only** to apply one audio-driven brightness multiplier to all sampled colors. At full combined intensity, silence goes dark and moderate accents can reach full picture brightness. At zero combined intensity the picture stays at its original brightness. TV audio sync keeps its own selected reaction.

The dashboard reports the signal state and received PCM bytes. Quiet audio fades out. A stalled recorder fades out and reopens with retry backoff. Switching between the two audio modes keeps the audio stream open. A change in the TV source identifier across two polls reopens capture on the new input.

## Commands it runs

- `systemctl is-active`, `stop`, and `reset-failed` manage the shard's capture service. After a failed stop, `systemctl show --property=LoadState` checks whether the unit is already gone. `systemd-run` runs the bundled helper under `/usr/bin/dotnet`.
- Node reads the helper status and preview with filesystem APIs.
- `busctl` queries the TV's HDR status during picture capture.
- The helper runs `arecord` as root in both audio modes to read stereo 48 kHz S16_LE PCM from an identified Samsung playback dump. Before each recorder launch the helper reads card 0's ID and capture info (including `/proc/asound/card0/pcm5c/info`). On `sdpaudio` it accepts the exact label `pcm dump0 pcmdump0 codec-5` at device 5 or `pcm dump1 pcmdump1 codec-6` at device 6. The helper checks for the primary label at startup and before each recorder launch. When it observes that label, it ties the device to the current Linux boot and the registered sound device. If Samsung later replaces the primary label with exactly `id: 5` and an empty name, the helper checks that binding before reopening it. A changed device invalidates the cached match. On kernel 5.4.77, if the cached match is unavailable, the helper can also recognize the primary dump by checking the Samsung SDP driver and device-tree path, exactly three capture devices at 5–7, all three PCM DUMP links, the named dump2 at 7, the expected neighboring ALSA entries, and stable primary device identity. A numeric ID by itself or a conflicting name is never sufficient. The helper uses `/usr/bin/stat` to read the sysfs and device-node identities. It keeps the verified binding in memory and saves it as a privileged extended attribute on `runtime/` when the filesystem supports it. The dump can return silence depending on the TV route. PCM is processed in memory. Only derived levels, byte counts, and lighting output are retained. Audio samples are never written to disk or sent to WLED.
- The shard uses HTTP port 80 for `GET /json/info`, `GET /json/state` and `POST /json/state`. UDP output uses DDP port 4048 or WLED DNRGB port 21324.
- The helper runs as root and reads the video plane through Samsung private libraries (`libvideo-capture`, `libvideoenhance`) plus vconf `memory/system/source_type`.
- The helper is 32-bit-only. It refuses 64-bit runtimes before native pointer access. If startup fails, Vetro retries with backoff and gives up after five attempts until Start is pressed again.
- If WLED is unavailable during startup, the shard retries validation with backoff. Capture stays disabled until validation succeeds. After five failed validation attempts, press Start to begin a new set of attempts.
- The private 0700 `runtime/` directory contains `rate.txt`, `preview.b64` and `capture-heartbeat`. The shard refuses a symlink at that directory. Vetro renews the heartbeat every two seconds during capture. The last 20 lifecycle events for the current helper are in runtime/capture-lifecycle.txt. On stop, Vetro removes the heartbeat and waits for the service to exit before restarting or restoring WLED power. The worker finishes its native call, joins the edge sampler and releases native memory before exiting. Ordinary picture settings and repeat Start requests keep the same helper. Native failures back off without repeatedly unloading the library. The helper exits when the heartbeat is removed or becomes more than eight seconds old, including after a Vetro crash. The shard folder contains `hdr-state`, `picture-recovery-until`, config, and the installed helper DLL and runtime manifests.

## Building the helper

Run both commands with the pinned .NET SDK 8.0.100.

```
node scripts/build-wled-screen-sync-helper.cjs
node scripts/build-wled-screen-sync-helper.cjs --check
```

The build compiles `PlaybackBinding.cs`, `Audio.cs`, `Colour.cs`, `VideoPlaneCapture.cs`, and `Tuning.cs` through `helpers/wled-screen-sync/WledScreenSync.csproj`, then writes `payload.b64`, `Colour.runtimeconfig.json`, and `Colour.deps.json` beside the Shard source. CI rebuilds the helper and compares the generated DLL SHA-256 to the embedded payload.
