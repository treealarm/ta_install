# Findings on a real Windows machine

What the installer did on real hardware, as opposed to the CI runner. Each entry says what was
checked, what happened, why, and what was done about it. Newest run first.

## 2026-12-21: Media Foundation on the legacy Intel Quick Sync MFT (192.168.1.82)

The i5-3450 (Ivy Bridge, Intel HD Graphics 2500, driver 10.18.10.4358), replace the installed
services with the Windows CI build of ta_vms' `media-foundation-intel-mft` branch
(ta_roienc with the two fixes below), fresh databases (the November set aside as `*_nov09`).

`transcode_device_test`, run on the box:
- qsv declines: `no QSV runtime on the Intel d3d11va device`; vaapi is not in the build; nvenc
  has no NVIDIA card.
- mediafoundation H.264 -> H.264 reaches the legacy MFT
  `Intel® Quick Sync Video H.264 Encoder MFT` (Intel Media SDK 6.15.6.2): decoded on `d3d11va`,
  0 uploaded, 0 converted, 30 frames, 30 pictures right. 100 consecutive runs passed after the
  fixes; before them one run in three produced one wrong picture (29 of 30 right).
- mediafoundation HEVC Main -> H.264: the HD 2500 has no hardware HEVC decoder. libavcodec
  offers `d3d11va`, the hwaccel fails to initialise and the decoder falls back to the CPU:
  30 uploaded, 30 converted, 30 pictures right. The test reports this source as `skip` with the
  reason -- there is no zero-copy path without a hardware decoder, but the hardware encoder
  works; a CPU decode feeding it is a path vms accepts.

Two defects in ta_roienc (roi_transcode, branch `media-foundation-intel-mft`):
- **Frame lifetime.** mfenc drops its AVFrame as soon as an asynchronous MFT's ProcessInput
  returns, while the MFT still reads the texture; the decoder's pool recycles the array slice
  as soon as the AVBuffer reference is gone. Hardware frames submitted to the Media Foundation
  engine are now kept alive until their packet is received.
- **D3D11 ordering.** The MFT reads the input texture on a context of its own, so the decoder's
  asynchronously queued write is not ordered against that read. On a recycled surface the MFT
  sometimes encoded the previous occupant -- always four frames earlier, the pool's in-flight
  depth (measured: output 5 showed frame 1, 12 showed 8, 14 showed 10, 26 showed 22) -- which
  with retention alone still happened in about a third of runs. An event query queued on the
  shared D3D11 context after the decode (and after an upload) and waited on before the frame is
  handed to the MFT fixed it: 100 of 100 runs pass.

Also fixed in `PictureDecoder`: when libavcodec retries `get_format` with software after a
hwaccel fails to initialise (HEVC on this device), the hardware name was left set from the
first offer; it is now cleared, so the report and vms log say `decoding on the CPU` instead of
`d3d11va`.

`vms` live check, same build: default order `vaapi -> nvenc -> qsv -> mediafoundation`; a
1080p25 HEVC 4 Mbit/s stream (`testsrc2`, libx265) published into MediaMTX with `transcode_hevc`
on logs `hw_transcode_processor: hevc -> h264, backend 'h264_mf (Media Foundation, no
regions)', target 3888000 bit/s` and `decoding on the CPU, encoding on 'h264_mf (Media
Foundation, no regions)'`; the pushed MediaMTX path is H.264 1920x1080 Constrained Baseline at
25 fps and decodes cleanly (100 frames through ffmpeg, no errors). First frame took ~0.9 s to
process once; no further stall warnings. Test camera removed and `transcode_hevc` turned back
off; the box keeps the new build and the fresh databases.

Not checked: the QSV encoder on Windows (no oneVPL runtime on this machine), HEVC 10-bit, and
which adapter the MFT picks on a multi-GPU machine.

## 2026-12-21: Media Foundation hardware MFT (192.168.1.100)

The core installation on the i5-750 with the GTX 1050 Ti (driver 582.53), its `vms` replaced by the
CI build of ta_vms' `media-foundation-encoder` branch (ta_vms 4ca3255, roi_transcode 98b9a45),
`VMS_VIDEO_ENCODER=mediafoundation` and then `nvenc` for the comparison. Source: 1080p25 HEVC
Main 4 Mbit/s (`testsrc2`, libx265) published from the LAN into the machine's MediaMTX,
`transcode_hevc` on, one headless-Chrome viewer per stream from the Linux machine; vms and
MediaMTX CPU and nvidia-smi sampled over 60 s.

`transcode_device_test`, built by the windows workflow and run on the box: `nvenc` and
`mediafoundation` both encode H.264 -> H.264 and HEVC Main -> H.264 from a `d3d11va` decode with
0 frames uploaded, 0 converted and 30 pictures right; the log prints
`MFT name: 'NVIDIA H.264 Encoder MFT'`. qsv declines (no Intel adapter) and vaapi is not in the
build. On the GitHub runner the test skips mediafoundation with "no d3d11va device for Media
Foundation: no Direct3D 11 adapter".

| One stream | vms | MediaMTX | GPU enc/dec | viewer |
|---|---|---|---|---|
| NVENC | 5.5 % of a core | 9.6 % | 10 % / 8 % | 25–26 fps, 3.98–4.12 Mbit/s, jitter 12–13 ms, 0 lost |
| Media Foundation | 4.0 % | 11.0 % | 10 % / 7 % | 25 fps, 3.87–3.95 Mbit/s, jitter 11–14 ms, 0 lost |

| Four streams | vms | MediaMTX | GPU enc/dec | viewers |
|---|---|---|---|---|
| NVENC | 21.0 % | 27.1 % | 36 % / 30 % | 24–25 fps each, 3.83–4.10 Mbit/s, jitter 19–27 ms, 0 lost, 2 freezes on three viewers |
| Media Foundation | 22.5 % | 30.0 % | 39 % / 31 % | 26–27 fps each, 4.04–4.15 Mbit/s, jitter 10–18 ms, 0 lost, up to 46 NACKs, at most 1 freeze |

The encoder target is 3.888 Mbit/s. vms logs `decoding on d3d11va, encoding on 'h264_mf
(Media Foundation, no regions)'`; the hardware MFT is guaranteed by `hw_encoding=1`
(`MFT_ENUM_FLAG_HARDWARE`), and the engine's one-frame probe declines an MFT that opens but does
not encode. It takes no regions and holds the bitrate with the MFT's own peak-constrained VBR.
When `VMS_VIDEO_ENCODER` is unset, Media Foundation comes last in vms's order (after NVENC and
QSV), so this machine still selects NVENC by default. Not checked: the Ivy Bridge at
192.168.1.82 (whether legacy Intel MFT is reached or declined) and which adapter the MFT picks on
a multi-GPU machine.

## 2026-12-21: services at boot before the network address (192.168.1.100)

`leet`, a core with `DAPR_HOST_IP=192.168.1.100` (DHCP), installed from October 2026. The boot race
of 2026-11-09 on the Wi-Fi box was reproduced by pointing `listeners.tcp.2` at an unassigned
address (`192.168.1.250`): `TaVms.RabbitMQ` starts, fails with `eaddrnotavail`, erlsrv restarts
Erlang a few times and the service ends Stopped (SCM events 7031/7023). With
`sc failure TaVms.RabbitMQ reset= 86400 actions= restart/5000/restart/15000/restart/30000` and
`failureflag 1` the SCM restarted it; when the configuration pointed at the real address again,
the next restart brought RabbitMQ up, `TaVmsHost` (Running, waiting for RabbitMQ) went on to start
the stack, and the web answered. No manual action.

PostgreSQL on a core has the same race silently: with `listen_addresses = 'localhost, <missing>'`
it logs `WARNING: could not create listen socket` and listens on the loopback only, never picking
up the address later, while the service is Running. Checked on a temporary instance in Docker.
`Install-TaVms.ps1` now gives `TaVms.RabbitMQ` the same restart actions as `TaVmsHost`
(`Set-RestartOnFailure`) and writes `listen_addresses = '*'` on a core.

The same box then took a full upgrade from the installed 0.1.8 (October) to the 0.1.11 candidate
from CI run 50808776841 (ta_install f13a14b): the bundle over the running installation, quiet,
exit 0 in 381 s; the script ran 16:47:57–16:49:26, rewrote the old version's `tavms.conf` to `*`,
re-registered RabbitMQ with its recovery actions, and `TaVmsHost` came up. PostgreSQL bound
`0.0.0.0` and `::` on 5434, RabbitMQ loopback and 192.168.1.100; the web answers http on the
loopback and https on the LAN address. The October databases predate VmsDb's `0000_init.sql`
baselines: `ta_cfg`, `ta_fs` and `ta_analytics` made `vmscfg`, `vmsfs` and `vmsanalytics` exit with
"has tables but no '0000_init.sql' baseline"; with the three databases dropped (dumped first) and
the host restarted, their baselines applied and all 31 processes ran.

Hand-running the installed script on the running core with an old `tavms.conf` worked: exit 0 in
68 s, `TaVmsHost` stopped first, PostgreSQL restarted with the new configuration (`WARNING: Waiting
for service 'TreeAlarm VMS' to stop...`), RabbitMQ re-registered and `TaVmsHost` started again.

Running it a second time, with nothing changed, found a bug of its own: `TaVmsHost` stays running
when the PostgreSQL configuration is unchanged, and because it depends on `TaVms.RabbitMQ`, the
`Stop-Service TaVms.RabbitMQ` in `Install-RabbitMq` fails silently; `rabbitmq-service.bat remove`
marks the still-running service for deletion and `install` fails with "The specified service has
been marked for deletion" (exit 1). `Install-RabbitMq` now stops `TaVmsHost` before removing the
old service too (`Install-HostService` starts it again at the end). With that, the second run:
exit 0 in 66 s, PostgreSQL untouched (same service and listener PIDs), `TaVmsHost` and RabbitMQ
restarted because the service is registered anew on every install, and the recovery actions set
again.

## 2026-10-27, evening: the v0.1.8 candidate on the Ivy Bridge, then as the core of a Linux node

192.168.1.82 (i5-3450, HD 2500, Wi-Fi): v0.1.7 installed fresh (151 s), a 1080p25 HEVC camera
recording on it for 50 minutes (50 clips, 1.4 GB), `transcode_hevc` on, one viewer. Then the
candidate (ta_vms 3cfb114, ta_install 2af342e) through the wizard, driven by UI Automation in
olga's console session.

- One page, the licence and Install; no "Files In Use". About **4 minutes** to the last page.
  26 processes up, the clips of 0.1.7 all there and recording on, live 1080p25 without loss.
- **QSV declines on an Ivy Bridge**, as it should: `no QSV runtime on the Intel d3d11va device`,
  and the stream goes to `video_transcode_processor` (libx264) at 88 % of a core, as on 0.1.7
  (89 %). Nothing to do for it (ta_vms `docs/future_plans/windows-hardware-encoders.md`).
- **Open opened Documents** instead of the browser. `InstallFolder` comes from the registry with a
  trailing `\`, so the argument the wizard hands Explorer was `"C:\Program Files\TreeAlarm
  VMS\\TreeAlarm VMS.url"`, and Explorer cannot parse a doubled `\`: it opens the user's
  Documents. A fresh install takes the bundle's default, which has none; the 2026-10-26 failure
  was an upgrade. BAFunctions now strips the `\` (`OnDetectComplete`); with the
  next installer (ta_install dc08d73, ta_vms 3cb1086) Open started the browser on
  `http://localhost:5134/`, after an upgrade through the wizard.
- **`Role=core` over the same version did nothing**: exit 0 within a second. Burn plans nothing for
  a bundle already installed, so the README's way of making a standalone the core never reached
  `Install-TaVms.ps1`. `/repair` did run it, but without stopping the stack first (the custom
  action's condition knew only upgrades), and ended in 3010. Now BAFunctions asks for a repair of
  the MSI whenever `Role` is given and the package is present (`OnPlanPackageBegin`), and the stop
  runs on `REINSTALL` too.
  With dc08d73, `/quiet Role=core Address=192.168.1.82` over that same core: `bafunctions requested:
  Repair`, the stack stopped and started again, **exit 0 after 200 s, `restart: None`**, the
  fingerprint printed again and unchanged, recording on.
- As the core (by that `/repair`): TLS authority and certificate made, the fingerprint printed,
  `LOCAL SERVICE` given read access to `tls-ca.key`, all kept by the next upgrade. **The MediaMTX
  row moved from 127.0.0.1 to 192.168.1.82 by itself**, the first time on hardware.
- A Linux node here (`lnx`, 192.168.1.45) joined over the core's web while enrollment was open;
  OnvifSim on the node and the HEVC camera on the core, each plays through both webs without loss.
  Joined again with the next installer's core: the package brought `tls/server.crt` for
  192.168.1.45, issued by the core's CA (the same fingerprint `TaVmsHost fingerprint` prints there).
- After 44 minutes as the core, the 15-minute renewal of streaming subscriptions left one consumer
  per RabbitMQ queue and the connection count where it started (18), and `vmsonvif`'s sidecar had
  used 1.2 s of CPU.

**Downloading the artifact on this machine was the slow part**: GitHub served it to the Wi-Fi box
at about 0.3 MB/s per connection, 35 minutes for 1 GB. Fetched on the Linux machine in 32 ranges in
parallel (curl `-r`, about 5 minutes) and passed over the LAN in one to three minutes.

## 2026-10-27: QSV on an Intel iGPU, and a developer's desktop as the host

A fresh standalone install from CI run 40475634878 (ta_install 229935a, ta_vms d596529) on an
i7-12700 desktop with UHD 770 and no other GPU: Windows 11 26200, Intel graphics driver 30.0.101.1371
of February 2022, not updated. No `VMS_VIDEO_ENCODER`. Source: 1080p25 HEVC from `testsrc`
(libx265 ultrafast, GOP 50) published into the installation's own MediaMTX, `transcode_hevc` on,
one viewer in headless Chrome on the same machine, CPU over 30 s.

| | vms | what it logs |
|---|---|---|
| default order, HEVC Main 4:2:0 | 9.5 % of a core, GPU video engine 4 % | `decoding on d3d11va, encoding on 'h264_qsv (Intel VPL mfxExtEncoderROI)'` |
| default order, HEVC RExt 4:4:4 (RGB) | 35 % | `decoding on the CPU, encoding on 'h264_qsv ...'` |
| `VMS_VIDEO_ENCODER=cpu` (`video_transcode_processor`) | 74 % | `no hardware backend requested, leaving this stream to the CPU path` |

- The order is `vaapi -> nvenc -> qsv`, and `backend: qsv ... opened; 2 declined before it`:
  VA-API is not in the Windows FFmpeg, and `Failed to find d3d11va adapter by vendor id 0x10de`
  is NVENC declining. So a 2022 driver is enough for the whole path, decode included.
- The 4:4:4 row is the test source, not vms: `testsrc` is RGB, and without `-pix_fmt yuv420p`
  libx265 encodes it as `gbrp`, profile RExt, which D3D11VA declines. Cameras send 4:2:0. Any
  test command for HEVC transcoding needs `-pix_fmt yuv420p`.
- Out of MediaMTX: 25.0 fps, a keyframe every 2 s, 500 packets in 20 s. The viewer showed clean
  frames (no green); headless Chrome itself dropped 3–11 % of them while rendering in software.
- On demand as designed: with nobody watching the transcode stopped after 30 s
  (`stopped WebRTC ... (idle)`), and opening the page started it again within 2 s. A source that
  dropped and came back was picked up again, and the viewer resumed, without anyone touching it.
- ta_vms' `windows-build` of 13ba0ce dropped into the same install: the stream URL's password is
  `***` in the log now (`RTSP connected [cam=...]: rtsp://vms_read:***@...`), same QSV path.

**The install failed the first time, behind a VPN.** `rabbitmqctl await_startup` timed out:
`unable to connect to epmd (port 4369) on ASUS-TUF: timeout`. RabbitMQ itself was up. The machine
name resolved first to a ZeroTier address, and while the VPN (AmneziaVPN, WireGuard, full tunnel)
was up, no address of the machine's own but the tunnel's was reachable from the machine itself.
Excluding those subnets from the tunnel let the next install through (exit 0, 26 processes up, no
restarts). A hosts entry does not help: Windows answers its own name from its adapters. The CLI
finds the node by the machine's name (`Install-TaVms.ps1`, the comment above the listeners), so
anything that makes the first address of that name unreachable fails the install. Fixed on
2026-10-28 with the node below.

**A second RabbitMQ on the machine.** The developer's own RabbitMQ (`C:\Program Files\Erlang OTP`,
service `RabbitMQ`, automatic) uses the node name `rabbit@ASUS-TUF` too. After a reboot both start
and one dies: `RabbitMQ: Erlang machine stopped instantly (distribution name conflict?)`. Ours
happened to win. A node name of our own (`tavms@localhost`) would avoid this and the VPN case both.

Done on 2026-10-28 (`rabbitmq-env-conf.bat`, written by `Install-TaVms.ps1`), with distribution
and epmd moved onto the loopback, which the machine's name had ruled out. Installed over the
previous build: exit 0 after 239 s, the old `rabbit@ASUS-TUF` database deleted, the user made again
on the new node, 26 processes up, the sidecars connected. Started cold (epmd killed first), the
service brought epmd up on `127.0.0.1:4369` and `[::1]:4369` and distribution on
`127.0.0.1:25672`. The developer's RabbitMQ could not be tried beside it: it no longer starts at
all (`cannot get bootfile start_sasl.boot`, its own Erlang). The names no longer collide, but two
brokers still want 5672 and 25672: ours takes a free AMQP port on its first install
(`Get-FreePort 5672`), so it only meets the other on a port when the other was stopped then.

The same install showed the other side of the 8554 fix below: onvifserver, failing to start every
minute while MediaMTX held the port, got it while the installer had the stack stopped, and
MediaMTX then could not start — this time with `mediamtx: port 8554 is held by onvifserver` in
`TaVmsHost.log`. With two programs that both want 8554 and restart themselves, one has to go.

**Port 8554 shared with another product, silently.** Elvees Orwell 2k's `onvifserver` (automatic)
listens on `0.0.0.0:8554`. With it stopped the install was fine; after a reboot both were up,
MediaMTX on `[::]:8554` and onvifserver on `0.0.0.0:8554`, and Windows allows that pair without an
error. A connection to `127.0.0.1:8554` — every publish from vms — reaches the more specific IPv4
socket, onvifserver. Nothing in the log says so. Fixed on 2026-10-28: MediaMTX's RTSP is on
`0.0.0.0:8554` on Windows (`MTX_RTSPADDRESS`), so the second program to start fails to bind —
onvifserver started after it now fails to start, and MediaMTX started after onvifserver exits with
`bind: Only one usage of each socket address`, the host logging `mediamtx: port 8554 is held by
onvifserver (pid ...)` with every restart, until the port is free and MediaMTX comes up by itself.
The rest of the stack starts meanwhile (the 30 s wait for MediaMTX's API runs out).

**Signed out by every restart of the service.** After `Restart-Service TaVmsHost` the open tab
landed on the login page: web_srv answered 11 s after the restart and Keycloak 7 s later, the
first API call got 401, the refresh got 401 as well — web_srv's `/api/auth/refresh` answered
every failure that way, Keycloak not listening included — and the browser took that as a refused
token. Restarting web-vms or keycloak alone did not do it. Fixed in ta_vms 16f4fba: the refresh
answers 503 unless Keycloak refused the token, and the browser keeps the session on a refresh
nobody answered.

**2026-10-28, the installer with the fix.** CI run 40678095162 (ta_install fb1ef3b, ta_vms
37c6bc6, which contains 16f4fba) over this install with `/quiet /norestart`: Burn planned an
upgrade of the related bundle, **exit 0 after 199 s, `restart: None`**, 26 processes up, the new
.NET 10.0.13 runtimes installed on the way. The camera `qsv-test` and the MediaMTX row
(`transcode_hevc` on) were there afterwards. With onvifserver stopped and the source on
`-pix_fmt yuv420p`, the same path as before: `decoding on d3d11va, encoding on 'h264_qsv (Intel
VPL mfxExtEncoderROI)'`, vms at **10.4 % of a core** over 30 s with one viewer (GPU video decode
8.7 %), clean 1920x1080 frames, 751 decoded in 30 s.

- Three `Restart-Service TaVmsHost` with the tab open: it stayed signed in every time, and its
  video came back by itself about a minute later. None of them reproduced the old failure,
  though: web_srv started listening 4–6 s before Keycloak, but its first answers came only after
  Keycloak was up — the window was never hit, so this alone proves nothing.
- So the window was made instead, by killing Keycloak's `java.exe` alone (TaVmsHost restarts it;
  13–17 s to listen). `/api/auth/refresh` then answered **503 `Identity provider unavailable`**,
  for a valid refresh token and a garbage one alike; with Keycloak back, 200 and 401. In the tab,
  the access token's signature spoiled in `localStorage` and the page reloaded: four API calls 401,
  refresh 503, three rounds of that over 17 s, **no login page, the refresh token kept**, and the
  first refresh after Keycloak was listening (3 s later) answered 200 and the tab went on.
- Killing only `kc.bat`'s `cmd.exe` leaves its `java.exe` holding 5160, and every restart
  TaVmsHost makes of keycloak then exits 1 until that java is killed. A normal stop takes the
  whole tree, so this needs someone killing the wrapper. Fixed the same day: each child runs in a
  job of its own, closed when it exits — killing `kc.bat` alone now logs `keycloak exited leaving 2
  process(es) of its own running; killed them` (java and the console host), and the next Keycloak
  started at once.
- **The first picture took 45–65 s after opening, here.** MediaMTX had the stream, but its answers
  to WHEP offers took 3–3.5 s when they came in time and longer than web_srv's 4 s
  (`WhepProxyService.MediaMtxOfferTimeout`) for the first minute: the browser got 503 and retried,
  and MediaMTX closed each abandoned session with `deadline exceeded while waiting connection`. On
  2026-10-27, on the same machine, a viewer started in 2 s. Measured further below.

**The same, built here.** ta_vms 37c6bc6 built on this machine against `M:\vcpkg` at the
CI-pinned c5a157 (ports 1.2 h, ffmpeg 9.0.1 with `qsv` and `nvcodec`; vms, .NET, tests, web
client and zip 4 min; the installer 7 min), installed over the CI one: exit 0 after 168 s,
`restart: None`, the camera and the MediaMTX row kept. Every check above came out the same:
`backend: qsv ... opened; 2 declined before it`, `decoding on d3d11va`, vms at 10.2 % of a core,
clean frames (751 decoded in 30 s), and with Keycloak killed the refresh answered 503, the tab
went through three rounds of 401 → 503 and stayed signed in, and a `Restart-Service` kept it
signed in too. The first attempt at the ports failed in aom with `strict.pm did not return a true
value`: vcpkg's extracted Strawberry Perl held 884 files of nothing but zero bytes, written just
before that morning's crash and never flushed. The archive was intact; deleting the extracted copy
was enough.

**Eight streams on QSV.** Eight cameras on the one HEVC source, each push started through web_srv
and kept up by an RTSP reader (`ffmpeg -c copy`): every one opened `h264_qsv` on D3D11VA, nothing
declined or fell back to the CPU, every path out of MediaMTX at 563 kbit/s. vms used 25 % of a
core with four and 38 % with eight; the GPU's video engine 28 % and 49 %.

**web_srv's HTTPS on Windows.** A second `web_srv.Server.exe` of the installation, with the
environment TaVmsHost gives web-vms, port 5199, `DAPR_HOST_IP=192.168.1.45` and a throwaway CA's
certificate for that address: plain HTTP on the loopback, nothing but TLS 1.3 on the address, the
leaf alone in the handshake, refused without the CA, and `ca.crt`, login and `/api/live/cameras`
answering over HTTPS. (curl on Schannel needs `--ssl-no-revoke` against a CA without a CRL; so
would anything else that checks revocation — a certificate of the core's CA has none either.)

**How long a viewer waits, measured.** Four fresh browsers per setting opened the camera while
the transcode was already running (another tab watching); the time is from the click to the first
decoded frame, the offer from the browser's POST to web_srv's answer:

| setting | first frame | WHEP offer answered |
|---|---|---|
| as installed | 7.0–8.6 s, once 14.8 s | 3.8–4.0 s, once 503 at the 4 s limit |
| STUN URL of the MediaMTX row empty | 5.7–6.2 s, once 12.3 s | 3.8–3.9 s, once 503 |
| MediaMTX on the Wi-Fi interface only (`webrtcIPsFromInterfacesList`) | 6.1–6.8 s | 3.0–3.2 s |
| MediaMTX on 127.0.0.1 only (`webrtcAdditionalHosts`) | 6.8–8.2 s | 3.7–3.8 s |

The empty STUN URL saves the browser's own gathering (up to 1.5 s) and nothing on MediaMTX's side,
which has no STUN. The interfaces do not explain it either: one interface was a little faster,
the loopback alone was not. At `logLevel: debug` a session went `connecting` 0.9 s after it was
created and `connected` 4.1 s after, and the 201 reached the browser at 4.0 s: the answer comes
when ICE has already connected, and the time goes into the connectivity checks. The remote
candidate is always `prflx` — the browser's host candidates are mDNS names (`*.local`), which
MediaMTX would have to resolve first; not verified. Since the answer takes 3–4 s and web_srv gives
up at 4 s, about one offer in five fails on this machine and costs the viewer another 5–6 s, and a
cold open (the transcode started by the click) took 15–17 s. Not fixed.

The machine switched itself off once during the run (Kernel-Power 41, bugcheck 0, no dump), with
libx265, a QSV transcode, headless Chrome and a `dotnet publish` going at once. The next day it
crashed again under a vcpkg build, with nothing of ours running: bugcheck 0x1E with C0000006 (an
in-page error), and the dump could not be written. WER holds older 0x7A KERNEL_DATA_INPAGE_ERROR
and 0x154 crashes as well. CPU at 30 % and full clock, so not heat: the machine's
own disk or memory, not something these results depend on.

## 2026-10-26, night: v0.1.7 as a core here, a Linux node, a camera on each

The released setup.exe of v0.1.7, `/quiet Role=core Address=192.168.1.100`, over the standalone
installation the wizard had just upgraded: **264 s**, exit 0, its data kept. `TaVmsHost package
asus` (2 285 bytes); the Linux machine next to it joined with `distributed.sh join` and `up`
(`treealarm/*:latest` of ta_vms 384fee1). Both in Consul at once, all 18 services passing — 11 on
the core, 7 on the node.

- Through the core's web: the core's MediaMTX row pointed at 192.168.1.100 by hand (it still said
  127.0.0.1 after `Role=core`, as on 2026-10-23; fixed afterwards: VmsCfg now moves a loopback row to
  `VMS_MTX_HOST` when that is an IP address — tried here with the row set back to 127.0.0.1 and that
  VmsCfg.dll swapped in, the row named 192.168.1.100 after the restart and the node's row was left
  alone) with `transcode_hevc` on; the node's MediaMTX added (host
  192.168.1.45, node `vms-asus`); a storage on the node's disk (`/data/media_storage`).
- Two cameras over ONVIF, each through its own node's `vmsonvif`: a Wi-Fi camera on the LAN
  (192.168.1.150, H.265 2560×1440) on the core's node, OnvifSim's master on the Linux node. VmsCfg
  gave each its own node's MediaMTX.
- **Both webs show both cameras**, and live video of each plays through either — headless Chrome
  for 30 s per web: the Wi-Fi camera at 2560×1440, 11–12 fps (transcoded on the core: `decoding on
  d3d11va, encoding on h264_nvenc`), the simulator at 640×360, 10 fps, no loss on any. Checked by
  the user in a browser too.
- Continuous recording on each node's own disk; the clips of both cameras are listed by either web
  and the oldest of each plays through either over HLS (first fragment whole, `moof`).
- The real camera 192.168.2.64 could not take part: the Linux machine's link to that network was
  down.

Afterwards the node and OnvifSim were stopped; the core stays installed here, with the two cameras.

## 2026-10-26, evening: the same upgrade through the wizard

The same candidate (ta_install 627e159) over a fresh v0.1.6 on 192.168.1.100, this time through the
wizard: started in the console user's session, elevated, and driven by UI Automation as on
2026-10-23, one HEVC camera recording.

- One page: the licence, Install and Cancel. No Options page and no role page on an upgrade, and
  **no "Files In Use"**. Install to the final page took **4 min 39 s**.
- After it: version 0.1.7, 26 processes running, no restarts; clips 2 → 3, recording went on.
- **Open did not open the browser.** The button was pressed, the wizard closed itself 6 s later as
  it does after a launch, and the bundle's log has no `Failed to launch target`. Nothing came up
  on the screen (the user watched it). The same launch done by hand right after — `explorer.exe`
  with the `.url` the wizard uses, in the same session — opened Chrome both elevated and not.
  On 2026-10-23 the same button through Explorer worked twice. Not found; it does not block a
  release (the Start menu and desktop shortcuts open the same page) and is to be looked at the next
  time the wizard runs.

## 2026-10-26, afternoon: upgrading the v0.1.6 release to main, on both machines

The candidate for v0.1.7: the installer of ta_install 627e159 (CI run 40312591238, ta_vms 384fee1),
unattended (`/quiet /norestart`), over the v0.1.6 release installed fresh on each machine with one
HEVC camera recording continuously (1080p25 test pattern published from the LAN, `transcode_hevc`
on). The wizard was not run: nobody was logged on at the first machine's console, and another
person was at the second's.

| | 192.168.1.100 (i5-750, GTX 1050 Ti) | 192.168.1.82 (i5-3450, HD 2500, Wi-Fi) |
|---|---|---|
| v0.1.6 fresh install | 332 s | 152 s, recordings on D: |
| upgrade to main | **283 s**, exit 0 | **220 s**, exit 0 |
| processes after it | 26 running, no restarts | 26 running, no restarts |
| clips | 18 → 20, the oldest still listed | 53 → 55, the oldest still listed |
| live HEVC | `decoding on d3d11va`, NVENC, vms 5.1 % of a core | NVENC declines, libx264, vms 87 % of a core |

- The clips recorded by 0.1.6 play after the upgrade: the oldest one's HLS playlist answers 200
  and its first fragment comes back whole (`moof`, 1 036 048 bytes), on both machines. Recording
  went on by itself; the gap is the upgrade's own downtime.
- Without an NVIDIA card the refusal reads as it should: `[D3D11VA] Failed to find d3d11va adapter
  by vendor id 0x10de` and `no NVIDIA d3d11va device: no NVIDIA card, or no driver for it`, at
  once, and the stream goes to the CPU path as before (0.1.6 said `no CUDA device` there).
- The viewer on the first machine got 25 fps, 3.9 Mbit/s, no loss — once its publisher was
  restarted. Before that, with two 1080p libx265 publishers and two viewers on one Linux machine
  on Wi-Fi, both viewers saw losses and freezes; the publisher had logged a 35.8 s lag, and with a
  fresh publisher alone they were gone. The source, not the upgrade.
- Taking 0.1.7 (the morning's install) off the first machine took **3 min 58 s**; the WiX
  installs on the second machine came off in 43 s and 64 s on 2026-10-25. Not looked into.
- The first machine was switched off in the middle, at 14:18, by its power button (winlogon on
  behalf of SYSTEM, reason 0x500ff), right after the 0.1.6 install. After the power came back the
  stack started by itself, and the test went on from there.

## 2026-10-26: NVENC on a Direct3D 11 device, decoding on D3D11VA

A fresh standalone install of v0.1.7 (ta_install bf937ed, 168 s), with only `vms` replaced by CI
builds of ta_vms' `d3d11` branch (roi_transcode `d3d11`: `DecodeEngine::D3d11va`, and NVENC on a
D3D11 device on the NVIDIA adapter, chosen by vendor id, instead of CUDA). The same source as
2026-10-22: 1080p25 HEVC at 4 Mbit/s (`testsrc2`, libx265) published from the LAN, `transcode_hevc`
on, viewers in headless Chrome on another machine, CPU over 60 s. The console user had Roblox
open; the machine was at 3–8 % before each run.

| | vms | NVENC enc / dec | sessions | what the viewers got |
|---|---|---|---|---|
| v0.1.7 as released (CUDA), one stream | 4.9 % of a core | 5 % / 4 % | 1 | 25 fps, 3.9 Mbit/s, no loss, jitter buffer 57–67 ms |
| D3D11, one stream | 5.1 % | 4 % / 4 % | 1 | 25 fps, 3.9 Mbit/s, no loss, jitter buffer 12–14 ms |
| D3D11, four streams | 18.6 % | 18 % / 15 % | 4 | 25 fps each, 3.9 Mbit/s, no loss, 15–19 ms |

- vms logs `decoding on d3d11va, encoding on 'h264_nvenc (NVIDIA NVENC, no regions)'`, and
  `[D3D11VA] Using device 10de:1c82 (NVIDIA GeForce GTX 1050 Ti)`. `nvcuvid.dll` (CUDA's decoder)
  is not loaded any more; `nvcuda.dll` still is — NVENC's own runtime loads it.
- The cost is the same as on CUDA: the gain is that the decode in front of NVENC is the one every
  Windows GPU has, which a QSV or AMF encoder can share. The jitter buffer difference was steady
  over the runs but was not looked into.
- **Fixed on the way: NVENC never opened on D3D11.** The first build preallocated its upload pool
  as one texture array of 20, and D3D11 answered `Could not create the texture (80070057)`
  (E_INVALIDARG): every stream went to libx264 at 120 % of a core. A stock FFmpeg 8.1 on the same
  machine (left in `tavms-test\ffdiag`) showed why: an NV12 array of more than two textures with
  no bind flags is refused, and the device option `RTV` that would bind them reaches the decoder's
  textures as well, after which NVENC refuses to open — while D3D11VA decode into NVENC on a plain
  device works, with 32 extra decoder surfaces too. The upload pool now starts empty and makes
  single textures (roi_transcode 56d5174).
- The upload pool itself, checked with HEVC 4:4:4, which Pascal cannot decode: `decoding on the
  CPU`, encoding on NVENC, 25 fps to the viewer. vms at 72 % of a core, the software decode.

## 2026-10-25, evening: a web on every machine, a MediaMTX on the node

The installer of ta_install ab43dd8 (CI run 40217110528, every job green; ta_vms 8c981d9), on the
machine below, as a node of a core on the Linux machine next to it, both from that commit. The point:
an operator opens any machine's web and sees the whole deployment, and a node's cameras' live
video comes from the node's own MediaMTX.

- `Role=node Address=192.168.1.82 NodePackage=...` (MediaMTX by default): **93 s**. site.env got
  `KEYCLOAK_URL=http://192.168.1.45:8180` (the core's), an empty `MT_ADMIN_PORT` and
  `TAVMS_MEDIAMTX=1`; the firewall the web, RTSP, WebRTC media and "MediaMTX API and WHEP". Six
  services healthy in the core's Consul, `web-vms-nhu` among them.
- **Everything below went through the node's web** (`192.168.1.82:5134`), logged in at the core's
  Keycloak: the node's MediaMTX added with the shared one's accounts, OnvifSim's map pair added on
  `vms-nhu` and its plan pair on the core's `vms`. VmsCfg gave the node's cameras the node's
  MediaMTX and the core's the shared one, with no choice made in the request.
- Both webs list the same four cameras. **Live video** (aiortc as the browser, 6–8 s each): the
  node's camera through either web came from `192.168.1.82:8189`, the node's MediaMTX; the core's
  camera from the core's. The first offer after a stream went idle got the documented 503 ("stream is
  still starting, retry"), which the player retries.
- **The archive across**: each web lists both cameras' clips, and plays a clip of the other
  machine's camera (an fMP4 segment through `/api/arch/hls`). **PTZ across**: each web turned the
  other machine's PTZ to the requested position. **Edge import** through the node's web filled a
  63.6 s hole from the camera's card.
- From the LAN the node now answers on its web (5134), MediaMTX (8554, 8889, 9997) and the web's
  sidecar (19011) besides Consul and the other sidecars. MediaMTX also listened on **8892**: MoQ
  (Media over QUIC, reading and publishing on 8892/8893), on by default in newer MediaMTX. Now off
  (`MTX_MOQ=no`) in services.json and the distributed compose; checked on both machines, live video
  unchanged. The standalone compose publishes only the ports it names, so 8892 never left it.

Not tried here: a node with `NodeMediaMtx=0` (TaVmsHost.Tests covers what it runs) and the
checkbox on the wizard's Role page (the install was unattended).

## 2026-10-25: the same machine as a node of a Linux core, Consul's key off the command line

The installer of ta_install 919163d (CI run 40204151038, whose `core` job passed; ta_vms 8f22563),
on the machine below, as a node of a core on the Linux machine next to it (`distributed.sh core
192.168.1.45`, `treealarm/*:latest` of ta_vms dcf646f). The point was the gossip key, which now
reaches Consul through `CONSUL_LOCAL_CONFIG` in compose and `distributed\consul.json` on Windows.

- The standalone installation came off in 43 s; `Role=node Address=192.168.1.82
  NodePackage=node-nhu.tar.gz` took **55 s**, and the node joined the core's Consul at once, its
  five services healthy within two minutes.
- **The key is on no command line**: `consul.exe agent ... -config-file=...\distributed\consul.json`,
  the file readable by SYSTEM, Administrators and LocalService only; on the core neither `ps` nor
  `docker top` shows it. Gossip encrypted on both, 8302 closed on both.
- OnvifSim's four cameras on `vms-nhu`, added through the core's web: ONVIF through
  `vmsonvif-nhu`, the masters' detections in the core. **Edge import through the node**: a 64.0 s
  hole filled from the camera's card, the first recovered clip 1.8 s before the hole, on a key frame.
- From the LAN the node answered on Consul's 8301 and the sidecars' 19013–19016 and 19018 only,
  as the first box did.
- The machine went off the network for an hour in the middle: Kernel-Power 42 with reason 4
  (application API) and target S4, and a boot of type 1 — a shutdown from the Start menu with Fast
  Startup, which hibernates the kernel and leaves the boot time as it was. Not sleep: idle sleep is
  off on this machine. Nothing of ours keeps Windows awake, but nothing was seen to need it.

The node was taken off again (64 s); the machine is left with nothing of ours installed.

## 2026-10-25: a second machine — a fresh install, a power cut, and the logs

A second box for when the first is busy: DESKTOP-NHU77Q0, Windows 10 Pro 22H2, Russian locale,
Intel Core i5-3450 (Ivy Bridge, HD Graphics 2500, no discrete GPU), 7.7 GB, on Wi-Fi, 17 GB free on
C: and the archive put on D:. Someone else uses it at the console.

- **A fresh install**, the CI build of ta_install 7876bda (ta_vms 8f22563),
  `ta_vms-setup-x64.exe /quiet /norestart StorageFolder=D:\TreeAlarm`: **197 s**, exit code 0, the
  three services running and the web interface answering. The first run of the installer on a
  machine that never had it; every earlier entry is an upgrade.
- **The power went** seven minutes later (Kernel-Power 41, no bugcheck, the power button not
  pressed; 260 of the 287 boots in that machine's log follow one). After the boot the whole stack came up
  on its own: PostgreSQL and RabbitMQ recovered, all 26 processes started, the web interface 200.
- **The logs, measured.** With no camera at all, 288 KB every five minutes (80 MB a day), nearly
  all of it in `host-logs\vmscfg.log`: ASP.NET's own console logger, which the services never
  removed, wrote two lines for every gRPC request and the text of every SQL command at Information
  — none of it in the services' own logs, where `Microsoft` is held at Warning. With the OnvifSim
  cameras added, `vmsutils` wrote four lines per MediaMTX API call (IHttpClientFactory). Ten PTZ
  status calls to a camera that was off wrote 316 KB: the SOAP envelope of each request at Debug,
  and OnvifLib's "connection refused" with its whole stack, six times per call. The Russian text of
  that error reached `host-logs` as mojibake (the console's code page, 866, read as UTF-8). Fixed
  in ta_vms (VmsLog: Serilog the only provider, OnvifLib under a category of its own at
  Information, HttpClient at Warning, a redirected console in UTF-8) and in OnvifLib (an unreachable
  camera without its stack), tried here by replacing the DLLs: no camera, nothing in five minutes;
  the ten calls 20 KB, the error text readable. What is left is in ta_vms
  `docs/future_plans/log-volume-leftovers.md`.
- **Edge import works on Windows**, the first time it could be tried: OnvifSim's Profile G
  (`tests/onvifsim/onvifsim_lab.py edge` in ta_vms, the sim on the Linux machine). sim-master off
  the network for 60 s and recording on its own card; once it was back, the 64.7 s hole was found,
  replayed from the camera and filed, the first recovered clip 6.9 s before the hole and 0.54 s
  from a key frame of the camera's recording. Clips under `D:\TreeAlarm\media_storage`.
- **Docker kept container output for ever** — no `logging` in either compose file, and json-file
  rotates nothing by default. Both now bound it at 10 MB × 3 per container.

## 2026-10-23: a core and a node on two machines, both ways

The installer of ta_install bf937ed (CI run 39997009100, ta_vms 49228fc), this box as one machine
of the pair and the Linux machine next to it (compose, `treealarm/*:latest`) as the other. The
Linux images carry daprd 1.19.0, the installer 1.18.7: the two talk without trouble.

**A: the core here, the node on Linux.** `Role=core Address=192.168.1.100` over the standalone
0.1.7 installation took 5.0 minutes and kept its data. Consul's server died twice before running:
`sync ...\consul\raft\wal: Access is denied`. Its default log store, wal, fsyncs the directory
whenever it opens or removes a segment, and Windows does not allow that on a directory handle; the
third start found its files made and ran, until the next segment. `services.json` now gives the
server `raft_logstore { backend = "boltdb" }`, and the CI's core job fails on any restart of
Consul, Sentry or placement. With that, nothing restarted and all eleven sidecars were healthy.

`TaVmsHost package asus` wrote a 1 948-byte package; the Linux machine joined with
`distributed.sh join` and came up with its five services healthy in the core's Consul (16 checks,
two members). Then, all through the core's web interface:

- the real camera on the Linux machine's camera network (192.168.2.64) answered ONVIF through
  `vmsonvif-asus`, 2.9 s for the profiles;
- the MediaMTX server still named 127.0.0.1, as `TaVmsHost core` warns; with its host set to
  192.168.1.100, `vms-asus` measured 2688×1520 and 640×360 at 25 fps and published both to the
  core's MediaMTX, and Chrome played the main stream through the core's WHEP at 25 fps, no loss;
- recording started once a storage on the node's own disk was assigned (none is by default, now in
  the README); its clips were in the core's index and played back through the core;
- the node's logs came through `vmslogger-asus`; its actors registered with the core's placement.

From the LAN the core answered on what its role needs (5134, 8013, 8554, PostgreSQL 5434, RabbitMQ
5672, placement 6050, Sentry 6055, Consul 8300 and 8301, the sidecars' 19011–19027), and also on
MediaMTX's 8889 and 9997 (now on the core's address, behind its credentials), the health and metrics
ports of Sentry and placement, Consul's 8302 (all in ta_vms `docs/future_plans/distributed-hardening.md`)
and 5432, this box's own PostgreSQL. Closed: Consul's 8500, every sidecar API and every app port.
This box's Ethernet is a Private network and its Private firewall profile is off, so here nothing is
closed by the firewall: only what listens on the loopback is out of reach.

**B: the core on Linux, the node here.** The core uninstalled in 2.4 minutes, its data directory
moved aside. `Role=node NodePackage=... Address=192.168.1.100` took 1.2 minutes: no database,
broker or web interface, the service up with `consul-agent` and five services healthy in the Linux
core's Consul. A camera of OnvifSim (on the Linux machine) on `vms-win`: ONVIF profiles through
`vmsonvif-win` (11 s, the first call), live video through the Linux core's WHEP, PTZ moved through
the core, the archive in the core's index and played back, the logs through `vmslogger-win`. From
the LAN the node answered on Consul's 8301 and the sidecars' 19013–19016 and 19018 only.

Two things for ta_vms, written up there under `docs/future_plans/`: recording here began 96 s after
the storage was assigned, against ten on the Linux node (`storage-assignment-delay.md`); and the
Linux core's own VmsFs never subscribed to its topics at all, which TaVmsHost's start order hides on
Windows (`streaming-subscription-recovery.md`). Both fixed on 2026-10-24: every subscriber now opens
its stream again whenever it ends (ta_vms 8519590), and VmsFs no longer caches a failed or
superseded storage fetch (4734417, with video_srv's side in 8f22563); on the dev stack a new
assignment then reached the recorder in 2 s.

Taking the node off took 11 minutes, with the console user's game holding the CPU at 99%. Left on
the box: nothing installed; the data directory of this test's core, which was the standalone
installation before, moved to `C:\ProgramData\TreeAlarm\VMS.core-bak`.

## 2026-10-23: an upgrade through the wizard that took 28 minutes

The wizard upgrade to 0b04dab (from de6e28f) started at 16:23, was left on its last page, and
was closed in the next session. Exit code 0, the stack up and the web interface answering; but
16:26 to 16:54 in the MSI, against 4–7 minutes for the upgrades above. By its log (every line is
the elevated part, `MSI (s)`):

| Phase | |
|---|---|
| CostFinalize, MigrateFeatureStates, InstallValidate: costing 13 301 components | 196 s + 247 s + 308 s |
| the old package's removal | 168 s |
| TaVmsSetUp (Install-TaVms.ps1, the web interface's wait included) | 320 s |
| committing, removing the rollback copies | 224 s |

Costing alone took twelve minutes, where it takes under one; nothing in the MSI's own work
explains that. The machine was in use meanwhile: the console session (another user) had Roblox
running, which by the evening had 1 100 s of CPU, and Defender had 1 900 s since the morning, on
four cores of an i5-750. Contention is the likely cause; it was not measured at the time, so it is
not proven. Nothing to change in the installer for it.

Found on the way, and not ours to fix: Defender on this machine excludes `C:\Windows`,
`C:\Windows\system32` and all of `C:\ProgramData`, and names among its exclusions files that are
typical of miners and droppers (`C:\ProgramData\WindowsTask\AMD.exe`, `MicrosoftHost.exe`,
`C:\ProgramData\ReaItekHD\taskhost.exe`, `C:\WINDOWS\windefender.exe`) and of KMS activators.
None of them was running and no scheduled task starts them, but the machine should not be taken as
clean, and what is installed on it (site.env, a core's keys) treated accordingly.

## 2026-10-23: the wizard, upgrading WiX 0.1.6 to WiX 0.1.6

Four upgrades through the wizard, the stack running each time: the first by hand, the other three
driven by UI Automation in the interactive session (started elevated, so no UAC prompt). Each
over the build before it.

| Build | Files In Use | Open | Install button to the end |
|---|---|---|---|
| c198af7 over bb256ed, by hand | twice, 96 applications, NVIDIA Overlay first | failed | 7 min 11 s |
| 1e8d946 over c198af7 | Keycloak's java, then 112 applications | worked (elevated) | 5 min 15 s without the dialog |
| 0c67096 over 1e8d946 | epmd.exe | worked, through Explorer | 4 min 26 s |
| de6e28f over 0c67096 | none | worked, through Explorer | 4 min 23 s |

- **Fixed: "Files In Use" on every upgrade.** InstallValidate asks who holds the files it will
  replace, and the stack was still up: the old version's `TaVmsStop` runs only later, inside the
  transaction. Restart Manager (`DisableShutdown`, 7091247) made the check faster, not quieter —
  the dialog named Keycloak's java (Retry / Ignore / Exit), and the old package's removal checked
  again (112 applications, 53 s; the first answer is remembered, so it did not ask twice). `/quiet`
  answers the dialog by itself, which is why the CI upgrade job never showed it. An upgrade now
  stops the services and ends whatever runs from the installation directory before InstallValidate
  (447cf2e, de6e28f — epmd, which RabbitMQ leaves running, was next in line): 8 s, then 18 s and 3 s
  for the two InstallValidates, no dialog.

### The first run, by hand

The CI build of ta_install c198af7 (ta_vms 8a8e7e1) over the installation of bb256ed, run by hand
through the wizard for the first time: exit code 0, no restart, the web interface up. 7 min 11 s
from the Install button to the end, of which 2 min 22 s were the old package's files-in-use
check and the user's answers to it.

| Phase | |
|---|---|
| caching the MSI | 6 s |
| the new MSI: costing, InstallValidate through Restart Manager | 57 s |
| the old MSI's InstallValidate, the old way, with two dialogs | 51 s + 91 s |
| stopping the old stack (`Stop-TaVms.ps1`) | 10 s |
| removing the old files, copying the new | 95 s |
| `Install-TaVms.ps1` (`site.env` exists, kept) | 87 s, RabbitMQ 40 s of it |

- **A files-in-use dialog naming NVIDIA Overlay.** The old package is removed inside the new
  one's transaction, and it brings its own properties: bb256ed still had
  `MSIRESTARTMANAGERCONTROL=Disable`. Its InstallValidate ran before its `TaVmsStop`, with the
  whole stack up, looked for holders the old way and reported 96 applications twice: ours, and
  everything with a DLL of the same name loaded — NVIDIA Overlay (`jre\bin\msvcp140.dll`),
  PhoneExperienceHost, OneDrive. The dialog shows only processes with a window, so it named
  NVIDIA Overlay and none of ours. The new package's own InstallValidate went through Restart
  Manager and asked nothing this time; the next upgrades showed that was luck (above).
- **Fixed: the Options page came back on an upgrade.** The bundle looked for
  `config\site.env` from its unelevated process; `config` is open to administrators only, so the
  search failed with "access denied" (0x80070005) and the bundle took the install for a first
  one. Setting the archive's place there would have been ignored silently, as `Install-TaVms.ps1`
  keeps the one in `site.env`. It looks for the `config` directory now, which an unelevated
  process can see: checked on the box with a limited token (a8e3157).
- **The Open button did nothing.** Six clicks, six `Failed to launch target ...
  TreeAlarm VMS.url` (0x80070483, no application associated). WixStdBA calls `ShellExecuteEx`
  with "open"; the same call with the same flags, the same path (doubled backslash and all) and
  system32-only DLL search opened the page in Chrome from an SSH session, from the interactive
  session and from an MTA thread, and the wizard's own button worked when the wizard was started
  elevated. Not reproduced, so not explained: the button now starts Explorer with the shortcut
  (0c67096), which opened the page from a limited process and from the wizard. Not yet clicked in
  a wizard started through the UAC prompt.
- **The stop with the new VmsFs: 4.5 s, nothing killed.** VmsFs 0.9 s after the request (4.4 s
  and 7.0 s with the old one, which crashed on every stop), the whole stack 4.3 s. The old
  stack, stopped by the upgrade itself, took 10 s.

## 2026-10-22: HEVC transcoding on NVENC (GeForce GTX 1050 Ti)

The v0.1.6 installation with only `vms` replaced by CI builds of ta_vms' `nvenc` branch
(roi_transcode's `Engine::Nvenc`: `h264_nvenc` through libavcodec on a CUDA device, the decoder on
the same device). The same source as the CPU measurement below: 1080p25 HEVC at 4 Mbit/s
(`testsrc2`, libx265) published from the LAN into the machine's MediaMTX, `transcode_hevc` on,
viewers in headless Chrome on another machine, CPU over 60 s.

| One stream, one viewer | vms CPU | of the machine | what the viewer got |
|---|---|---|---|
| libx264 (`video_transcode_processor`), same day | 121 % of a core | 44 % | 25 fps, 3.9 Mbit/s |
| NVENC, constant QP (first build) | 7 % of a core | 26 % | 10 Mbit/s, losses and freezes |
| NVENC, VBR at the target (fixed) | 7–12 % of a core | 32 % | 25 fps, 3.9 Mbit/s, no loss |

- vms logs `decoding on cuda, encoding on 'h264_nvenc (NVIDIA NVENC, no regions)'`: NVDEC to
  NVENC without leaving the card. VA-API is tried first and declines in the same millisecond.
- **Fixed: the bitrate.** The first build ran NVENC at constant QP 23 and left the target to
  ta_roienc's outer loop, as VA-API does. That loop's actuator is a QP offset on the background,
  carried as a region, and libavcodec's nvenc reads no regions: the loop moved nothing and the
  test pattern went out at 10 Mbit/s against a 3.9 Mbit/s target, 16 000 packets lost at the
  start. NVENC now holds the target with its own VBR (roi_transcode f3ae689).
- **Fixed: a warning on every stream start**, "bitstream SEI requested but not supported", and a
  fallback counted for it: the live transcode asked for SEI it has nothing to put in (ta_vms
  e702525; VA-API did the same on Linux).
- **Eight sessions.** The ninth and tenth streams fail to open (`OpenEncodeSessionEx failed:
  incompatible client key (21)`, the GeForce session limit) and go to libx264, as designed. With
  eight on NVENC and two on libx264 the machine sat at 100 %.

| Streams on NVENC, one viewer each | vms | MediaMTX | machine | encoder / decoder | VRAM |
|---|---|---|---|---|---|
| 1 | 7–12 % of a core | 16 % | 32 % | 5 % / 4 % | 0.6 GB |
| 4 | 22 % | 31 % | 21 % | 22 % / 19 % | 1.5 GB |
| 8 | 40 % | 64 % | 41 % | 35 % / 23 % | 2.7 GB |

- The encoder keeps up with eight (25 fps each by `nvidia-smi`). Four viewers in one browser got
  25 fps each, with losses only in the first ten seconds, when four sessions start at once.
  Eight in one browser did not get a clean picture: MediaMTX logged `reader is too slow,
  discarding frames` for every session, and the test machine, which also encoded the source with
  libx265, stalled it for ten seconds. Not separated: delivering eight 1080p WebRTC streams needs a
  test with the source and the viewers on different machines.

Found on the way:
- **Fixed: every ASP.NET service ran as Development** in both installs, inherited from the dev
  `.env` (ta_install 378388c): Swagger UI was open on web_vms, and a request that threw got the
  developer exception page with a stack trace. Run as Production on the box: every process up,
  the API and live video the same.
- **Fixed: the web interface's root answered 401** since Keycloak came with 0.1.5 — the
  installer's shortcut opens exactly `http://localhost:5134/`. Routing runs before
  `UseDefaultFiles`, so "/" reached the SPA fallback endpoint, which demanded a token; only
  `/index.html` worked. The fallback is anonymous now (ta_vms dd4cfcb); with that build the root
  answers 200 with the login form and the API still 401 without a token.
- **Fixed: VmsFs crashed on every stop**, 19 times in its log since 2026-10-20: four of its
  hosted services are registered twice, disposed twice, and the second dispose cancelled a
  disposed token source. Usually the process exited anyway; once it hung, got killed at 8 s, and
  the stop took 14 s instead of 8 (ta_vms 8a8e7e1).
- Open: with the OnvifSim cameras unreachable, `vmsonvif-actors` fills a 10 MB log every 15
  minutes — every SOAP request at debug level and each exception twice, through ASP.NET's console
  logger and through Serilog. The Russian text of Windows socket errors arrives in the logs as
  mojibake (the console's OEM code page read as UTF-8).

## 2026-10-22: v0.1.6, the first WiX build, upgraded from v0.1.5 (Inno Setup)

The CI build of ta_install bb256ed (ta_vms 2851096), `ta_vms-setup-x64.exe /quiet /norestart`
over the Inno Setup installation of 0.1.5: **335 s**, exit code 0, the web interface answering 4 s
later. setup.exe is 466 MB (Inno 0.1.5: 477), the bare MSI 410 MB.

| Phase | |
|---|---|
| Burn: detect, plan | 8 s |
| system restore point, which then failed (VSS 0x8004230f) | 89 s |
| caching the MSI | 6 s |
| CostFinalize | 25 s |
| InstallValidate: costing finishing, then files in use | 21 s + 29 s |
| Inno Setup's uninstaller, stopping 0.1.5's stack | 32 s |
| ProcessComponents | 4 s |
| copying the files | 27 s |
| `Install-TaVms.ps1` | 74 s |

- **The restore point** is something Burn does before every per-machine apply unless told not
  to; on the CI runners System Restore is off, so it never showed there. It would protect the
  program folder, never the data. Fixed: `DisableSystemRestore="yes"`.
- **Files in use, the slow way.** The stack still runs when InstallValidate looks at the files it
  will replace, and it found 2468 of them held. With `MSIRESTARTMANAGERCONTROL=Disable` it looks
  for each holder by walking the processes, 29 s; it also named WhatsApp and msedgewebview2 as
  holders, for having a DLL of the same name loaded. Fixed: `DisableShutdown`, which detects
  through Restart Manager and still never closes or restarts anything.
- **The Inno step is a one-off** and was slow for the old reasons: 0.1.5's vms killed after 8 s,
  its Keycloak after 5 s (both fixed in 0.1.6). A WiX-to-WiX upgrade stops the stack with
  `Stop-TaVms.ps1` instead.
- Checked after the upgrade: the three services running, `site.env` byte for byte the same, the
  Inno registration and `unins000.exe` gone, one "TreeAlarm VMS" in Apps and Features (0.1.6).
  Package Cache 540 MB before, 541 after: `Cache="remove"` leaves the MSI out of it, Burn keeps only
  its own engine for the uninstall.
- **Stopping the service: 7.8 s, nothing killed.** vms 0.3 s after the request (it used to be
  killed at 8 s), Keycloak 1.3 s with no "Terminate batch job", vmsfs the slowest at 4.4 s.
  Starting it: 0.8 s for the service, the whole stack running within a minute.
- The TreeAlarm admin was put back to `admin`/`admin` through Keycloak's admin API, first with
  `password-change-required` (it logged in and got 403 for the cameras until the password changed),
  then without it: the forced change is gone from the product (user, the same day), and admin
  sees all seven cameras straight away.
- The machine has an NVIDIA GeForce GTX 1050 Ti (driver 582.53, NVENC and NVDEC present), so a
  hardware encoder can be tried on it after all; the i5-750 itself has no Quick Sync.
- Not checked yet: the wizard (GUI), a WiX-to-WiX upgrade with the two fixes, an uninstall.

## 2026-10-21: v0.1.5, upgraded from v0.1.4

The first release with Keycloak and user administration (multitenant_admin). Upgrade
`/VERYSILENT`: **216 s**. setup.exe is 477 MB, Keycloak and its Java runtime being the difference.

| Phase | 0.1.4 | 0.1.5 |
|---|---|---|
| loader, extracting `Stop-TaVms.ps1` | 5 s | 8 s |
| stopping the services | 12 s | 12 s |
| deleting the old directories | 9 s | 2 s |
| unpacking | 64 s | 106 s |
| site.env, data directories, PostgreSQL | | 4 s |
| RabbitMQ | 26 s | 29 s |
| firewall, service, web interface up | 29 s | 54 s |

The last row grew because Keycloak's JVM starts beside the 24 other processes and takes the CPU
from them: they came up in 35 s, not 27. Nothing waits for Keycloak itself.

- **Keycloak.** First start 49 s, 21 of them creating its schema in the new `ta_keycloak`
  database, then the realm imported; later starts 16-18 s. 443 MB working set, all of the
  installation's processes 3.2 GB (2.6 GB before).
- **It listened on the LAN.** Keycloak's `start` defaults to a clustered cache, and JGroups bound
  `192.168.1.100:7800` and `*:57800` to look for other Keycloak nodes. Fixed: `KC_CACHE=local`
  (a runtime option; `kc build --cache=local` is not persisted). Since then it listens on the
  loopback only, takes 364 MB and starts in 16 s.
- **Every service stop waited 5 s on `kc.bat`.** Ctrl+C stopped Keycloak's java in 1.1 s, and then
  cmd asked "Terminate batch job (Y/N)?" on its hidden console, until the supervisor gave up and
  killed it. Fixed: the supervisor hands every child an empty stdin, and cmd, reading its end,
  finishes the batch at once (0.1 s, tried in a SYSTEM task as the service runs).
- **vms was killed on every stop**, here and in every earlier log: "vms did not stop within 8s".
  Not Windows: the same 26 s on Linux, with the cameras stopped one at a time and each reader
  waiting out a 5 s reconnect pause or socket timeout. Fixed in ta_vms 86629d4: 0.8 s while
  recording, with the open clip closed and complete.
- `site.env` got `KEYCLOAK_ADMIN_PASSWORD` added, nothing else in it changed.
- Over the LAN, from another machine: without a token every API answers 401, including
  `/api/media-mtx/servers`, which used to hand out the MediaMTX passwords. `admin`/`admin` logs in
  and gets 403 `password_change_required` for everything but the change; a password shorter than 8
  is refused; after the change all seven cameras are there and `admin`/`admin` no longer works.
- multitenant_admin on 8013, from the LAN: reports standalone mode and realm `tavms`; created an
  operator, who was made to change the password in TreeAlarm VMS, saw no cameras (none granted)
  and was refused by the console as not an administrator; deleted again. The administrator cannot
  delete their own account.
- Live WebRTC with a Keycloak token: first frame in 2.6 s. Recording resumed a minute after the
  simulator came back.
- The machine went off at 15:37 that day. Not a crash: winlogon powered it off on behalf of SYSTEM
  (event 1074), and TaVmsHost stopped everything within 9 s.

## 2026-10-21: v0.1.4, upgraded from v0.1.3

The fixes found below, on the same machine. Upgrade `/VERYSILENT`: **152 s** (0.1.3: 376 s).
setup.exe is 279 MB (was 523), the installation 5 760 files (was about 29 000).

| Phase | 0.1.3 | 0.1.4 |
|---|---|---|
| loader, extracting `Stop-TaVms.ps1` | 46 s | 5 s |
| stopping the services | 13 s | 12 s |
| deleting the old directories | 12 s | 9 s |
| unpacking | 146 s | 64 s |
| VC++ redistributable | 90 s | 0 s (already installed, skipped) |
| PostgreSQL, RabbitMQ | about 40 s | 28 s, RabbitMQ 26 of them |
| firewall, service, web interface up | about 30 s | 29 s |

Since the upgrade:
- **A new camera has live video at once.** It was added, and its first WHEP offer was answered in
  1.3 s with the first frame at 4.3 s. vms re-pointed the push 2 s after the camera was configured.
  One failed attempt before that is still logged: it uses the environment's default target, which
  the Windows install leaves empty.
- web-vms's sidecar no longer logs `error getting topics from app`.

What is left of the six minutes is RabbitMQ's own boot and the 24 processes starting one after
another; neither depends on the installer.

## 2026-10-21: v0.1.3, upgraded from v0.1.2

**Machine.** Windows 10 Pro 22H2 (19045), Russian locale; Intel Core i5-750 (4 cores, 2009, no
Quick Sync); Realtek Ethernet, Radmin VPN, Bluetooth PAN, no Hyper-V. Cameras: OnvifSim on another
LAN host (`tests/onvifsim/onvifsim_lab.py --vms http://<box>:5134 --sim-host <sim host>` in ta_vms).

### Upgrade 0.1.2 -> 0.1.3: where the six minutes go

`/VERYSILENT` upgrade with `/LOG`, timed from outside: **376 s**, exit 0. From the Inno log, the
TaVmsHost log and the install transcript:

| Phase | Time | Why |
|---|---|---|
| setup.exe start to its log opening | 8 s | the loader checks the 523 MB file |
| extracting `Stop-TaVms.ps1` | 38 s | the archive is solid and the entry came last: the whole stage was decompressed to reach it |
| stopping TaVmsHost, RabbitMQ, PostgreSQL | 13 s | vmsfs 4 s, the sidecars 3 s, the rest under 1 s |
| `[InstallDelete]` of the old directories | 12 s | |
| unpacking | 146 s | 1.9 GB in 29 000 files, 684 MB / 16 000 of them pgAdmin 4 (below) |
| VC++ redistributable | 90 s | runs although the same version is installed; it tries to create a System Restore point first (VSS errors 8193/12292 in the Application log, every 15 s) |
| PostgreSQL and RabbitMQ re-registration, `rabbitmqctl` | about 40 s | RabbitMQ's own boot is 20 s of it ("Still booting" twice); each `rabbitmqctl` call is 1.5 s |
| TaVmsHost start to web interface up | 27 s | 24 processes one after another |

Measured separately and negligible: `TaVmsHost env` 0.2 s per call, `icacls` on the data directory
0.1 s (2 900 files).

**Fixed:**
- `scripts/Build-Stage.ps1` removed `pgsql\pgAdmin`, but the EDB archive calls it `pgAdmin 4`.
  It is removed now, with Erlang's `.pdb` files, docs, sources and examples; the stage fails when
  `pgsql` or `erlang` outgrows a size ceiling.
- `Install-TaVms.ps1` runs vc_redist only when the registered runtime is older than the bundled one.
- `ta_vms.iss` lists `Stop-TaVms.ps1` first in `[Files]`.
- The install transcript's step markers carry the time.

### After the upgrade
- Three services Running, `DisplayVersion` 0.1.3, "All 24 processes started" 21 s after TaVmsHost
  started.
- **Name resolution switched to sqlite** by itself: `dapr\config.yaml` names `sqlite`,
  `dapr\nameresolution.db` was created, no daprd log mentions mDNS after the upgrade. `site.env`
  had no resolver of its own, so nothing overrode `windows.env`.
- **Stored paths.** The 332 clips written by 0.1.2 have mixed separators
  (`sim-master2\main\2026/10/20/12\20261020T121401.mp4`), every clip since is `/`-only
  (`sim-master2/main/2026/10/21/07/20261021T074033.mp4`). An old clip still plays: its HLS playlist
  builds, a fragment and the whole-file download (61 s, H.264) come back 200. No migration needed.
- **Licences:** `LICENSE.txt`, `THIRD-PARTY-NOTICES.txt`, `licenses\vcpkg\` (25 files),
  `licenses\Dapr.txt`, `licenses\Erlang-OTP.txt`, and every `licenseFile` `versions.json` names are
  in the installation directory.
- **web-vms's sidecar** logs `error getting topics from app: invalid character '<'` on every start:
  web_srv has no `/dapr/subscribe`, so the SPA fallback answered with index.html. Fixed in ta_vms
  (an empty subscription list).
- **PTZ** after the resolver switch: the OnvifSim bench's `provision`, `calibrate` and
  `aim-check` pass; aim error 0.000°, the person wholly in the PTZ camera's picture 13 of 13 times.

### Storage on a Cyrillic path

A storage at `C:\ProgramData\TreeAlarm\VMS\Архив` (a test only: nothing in the product uses
Cyrillic, but an administrator may pick such a directory), with one camera assigned to it for 20
minutes:
- 20 segments written there; `clips.file_path` is `/`-separated, the storage root stays in VmsCfg.
- HLS playback, the whole-file download (what "export" of an archive clip is) and the archive
  frame JPEG — which vms opens with FFmpeg by absolute path — all answer 200.
- No error in the vms or VmsFs log.
- Left behind on the machine as a disabled storage, `arch-cyr`.

Not checked on hardware: a Cyrillic `VMS_EXPORT_BASE_PATH`. The code read it as a narrow string,
which Windows converts through the ANSI code page; fixed in ta_vms (read as UTF-8) without a run.

### Edge import

Not checked: OnvifSim implements no ONVIF Recording/Search/Replay, and the one camera with an
archive (192.168.2.64) is not reachable from the test LAN. The paths it records go through the same
UTF-8, `/`-separated helpers as live recording.

### Live video of a newly added camera (all platforms)

Found while measuring HEVC: a camera added while vms runs never reached MediaMTX, and vms logged
`failed to write rtsp header` every 3 s. The cause, reproduced on the Linux dev stack:
1. web_srv asks VmsCfg for the camera's MediaMTX server before the camera row exists, and gets none.
2. vms builds the push target from the environment's default, without the server's publish
   credentials; MediaMTX answers 401.
3. The first WHEP offer assigns the server, but VmsCfg did not announce that write, so vms kept the
   old target until it restarted.

Fixed in ta_vms: VmsCfg announces the assignment (`server-config-changed`) and vms re-points the
stream within a second; the RTSP log line now says why the header failed.

### HEVC transcoding CPU

1080p25 HEVC at 4 Mbit/s (`testsrc2`, libx265), published into the machine's MediaMTX, transcoded
to H.264 for one WebRTC viewer, with `transcode_hevc` on for the MediaMTX server:

| | vms CPU | of the machine |
|---|---|---|
| idle, stream connected, no viewer | 3–4 % of a core | 1 % |
| one viewer, transcoding | 135 % of a core | 34 % |

The viewer got a steady 25 fps at 1920x1080, first frame 2.2 s after the offer.
- The hardware engine is tried first and fails at once:
  `failed to open session: no H.264 encoder available: h264_vaapi: not in this FFmpeg build`,
  in the same second the stream starts. The CPU path behind it (libx264 `veryfast`,
  `zerolatency`) does the work.
- On this machine that is two, at most three, transcoded HEVC streams.

### Reboot

The stack comes back by itself.
- Boot to TaVmsHost start: 56 s.
- TaVmsHost start to all 24 processes: 37 s; RabbitMQ is the wait, about 14 s.
- Recording resumes within a minute; live video works.

**Fixed:** shutdown. Windows tells each child, on its hidden console, to exit about as soon as
the shutdown starts. The SCM's stop reached TaVmsHost 20 s later, and the supervisor restarted
every child that exited in the meantime. TaVmsHost now starts its stop from the same console event.
On the next reboot that came 5 s after the children, with two restarts instead of twenty. The last
segment before the reboot was closed and indexed in both cases.

### Uninstall and reinstall

- Uninstall, `/VERYSILENT`: 43 s. Afterwards there are no TaVmsHost, TaVms.Postgres or
  TaVms.RabbitMQ services, no uninstall key, no leftover processes (epmd included), no
  installation directory, firewall rules or shortcuts.
- `C:\ProgramData\TreeAlarm\VMS` is kept whole: `site.env`, the database, RabbitMQ's data, logs
  and the archive (391 files).
- The machine's own PostgreSQL 12 and 16 kept running beside ours throughout.
- Installing 0.1.3 again over the kept data: 298 s. All seven cameras came back, and a clip
  recorded by 0.1.2 still plays.

### Not checked, and why
- **WS-Discovery behind Hyper-V's vEthernet adapters.** OnvifLib skips every adapter whose name
  contains `veth`, which includes `vEthernet (...)`. This machine has no Hyper-V, so the problem
  could not be confirmed and OnvifLib was left alone. ONVIF discovery itself was not exercised
  either: the OnvifSim container does not answer multicast from another host.
- **Security, known and deferred:** without Keycloak the web interface is open to the LAN, and
  `GET /api/media-mtx/servers` returns the MediaMTX publish and read passwords with it. Own
  authorisation for standalone installs is a separate requirement.
