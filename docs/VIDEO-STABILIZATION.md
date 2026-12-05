# Video stabilization

Open a video and toggle **Stabilize** in the single top editing toolbar. The
prepared video automatically opens in the existing player; **Export copy** saves
those exact bytes as a new `-edited.mp4`. There is no modal stabilization dialog.
The toolbar's More menu contains a compact **Stabilization options** flyout.
There is no tool to find, configure or install, and no runtime downloads.
Everything runs locally inside PhotoLibrarian.

## Settings

| Setting | Default | Effect |
| --- | --- | --- |
| Auto-crop to remove unstable frame edges | On | Crops 8% from each edge and scales back up so no invalid edge pixels are shown. |
| Smoothness | Medium | Low (about 0.25 s), Medium (0.5 s) or High (1 s) Gaussian smoothing of the camera path. Higher is calmer but uses more of the crop margin. |
| Correct rotation (camera roll) | On | Off corrects only horizontal and vertical shake. |
| Lock frame | Off | Holds the view still like a tripod instead of smoothing camera moves. Best when the camera stays on one subject. The view stays perfectly still while the camera stays within about 60% of the crop margin; when the camera drifts or is re-aimed further, the view glides at a constant speed only as far as needed, with gently rounded starts and stops. Smoothness is not used. |

Preview preparation runs in the background with percentage progress and cancellation.
Changing an edit cancels the obsolete preparation and rebuilds after a short
pause; it does not require pressing a separate Prepare button. Stabilization
composes with brightness, contrast, rotation, playback speed, audio removal and trimming.
The **Playback speed** selector offers 0.5× and 0.75× slow motion and 1.5× and 2× fast
motion. Trim points are on the source timeline; the preview and export play the
same retimed selection. Retained source audio stays in sync and changes pitch:
lower when slowed down, higher when sped up. Replacement music plays at its
normal speed, starting at the beginning of the edited clip. A silent source stays
silent unless you add music. If Windows cannot keep the source frames at a
faster speed (for example, with irregular frame timing or an unsupported encoder
configuration), no preview is published. Choose a lower speed.
Toggle **Trim** to show a single range bar directly in the same toolbar row.
Drag its left handle inward to set the start and its right handle inward to set
the end; read-only in/out time labels show the selected boundaries. The handles
move in source-frame steps, including keyboard arrow adjustments. Control
tooltips describe the individual action; progress stays in the status bar.
Trim boundaries are frame-aligned, with decoded PCM audio cut to the same range.
A completed copy is published only after encoding succeeds; originals and
existing output files are never overwritten. The suggested name is
`<name>-edited.mp4`, or the first free `<name>-edited (1).mp4`, `(2)`, ... when
that video or its metadata sidecar already exists. The completed copy is
indexed and revealed in the grid before playback. Closing the viewer leaves the copy selected and scrolled into view;
no manual refresh is needed. If the copy is outside the current filters, it stays
visible alongside the filtered results until you change the browsing filters or search.
The preview file is finalized and checked before it opens in the player.
Export copies this prepared file instead of encoding a second time.
If indexing fails, the saved copy is kept and its path and
the error are shown in the status bar; the original remains open. The video ribbon shows video
editing tools only; photo-only commands and image zoom controls are hidden.

## Metadata

Each copy has a same-name `.xmp` sidecar containing safe descriptive metadata from
the source's embedded XMP, Windows video properties, and existing sidecar. Sidecar
edits take priority, with missing fields filled from the source. Titles, captions,
keywords, creators, copyright, ratings, capture dates, camera make/model, location,
and the PhotoLibrarian flag are retained where available. Localized text and XMP
arrays are preserved. Keep the MP4 and XMP together when moving the copy to another
computer; Explorer and players that ignore XMP sidecars may not display these fields.

Old duration, dimensions, orientation, codec/bitrate fields, face rectangles,
thumbnails and live photo-edit recipes are not copied. The MP4's track properties
come from the newly encoded video instead. Invalid sidecar metadata fails the export
explicitly rather than publishing a copy with silently lost metadata. The original
video and its sidecar are never modified.

## How it works

Stabilization is two passes over the clip, like the two-pass stabilizers in
vid.stab and OpenCV's `TwoPassStabilizer`, but implemented in this repository:

1. **Motion analysis.** Windows Media Foundation decodes the first video track
   to NV12. Each frame is first matched approximately: textured patches spread
   across a small (about 640-pixel-wide) luma image are block-matched, robust
   consensus rejects independently moving foreground subjects and ambiguous
   matches, and the search is centered on the previous frame's motion and then on
   a coarse whole-frame estimate, so fast, steady pans stay trackable (with a
   half-resolution retry for motion blur). That estimate then seeds a dense,
   coarse-to-fine Lucas-Kanade alignment on a 1280-pixel-wide image (Gauss-Newton
   over translation, rotation, brightness and rolling-shutter skew,
   with Tukey robust weights that ignore moving subjects). This refines the motion
   to a small fraction of a pixel; patch matching alone left about a pixel of
   random error per frame at 4K, which showed up as constant fine jitter. Each
   frame is also registered directly against a keyframe that is kept until the
   view changes too much, so small per-frame errors cannot accumulate into slow
   drift. Only these small images are kept, never full frames.
2. **Path planning.** The per-frame motions are accumulated into the camera path
   for the whole clip, which is then smoothed with a centered Gaussian (about
   half a second by default; see Smoothness). Because the smoother sees frames
   before and after each frame, intentional pans are followed instead of being
   held back and then released in a jump. The clip ends are extended by
   reflecting about a local straight-line fit, so a pan at the start or end is
   preserved too. Corrections that would exceed 8% translation, 0.06 rad of
   rotation, or (with auto-crop) the valid crop area are scaled back and
   re-smoothed, so limits never introduce a sudden step. Dropouts of up to 0.2 s
   are bridged by interpolating the neighboring motion; longer ones, such as
   scene cuts or flat frames, start a new path segment. With **Lock frame**, the
   target is instead the shortest ("taut string") path that stays within a band
   inside the margin: exactly constant wherever possible, otherwise straight
   constant-velocity segments, with corners rounded by a short Gaussian. This is
   the same idea as the L1-optimal camera paths used by YouTube's stabilizer.
3. **Render.** The clip is decoded again (with audio, decoded to PCM) and each
   frame's planned correction (combined with auto-crop scaling) is applied in a
   single resampling pass: Lanczos-3 for luma, so fine detail keeps nearly
   the same sharpness at every sub-pixel offset instead of pulsing, and bilinear
   for chroma.

**Rolling shutter.** Camera sensors read rows top to bottom, so fast handheld
shake (especially at telephoto) makes the picture wobble like jelly, which a
whole-frame correction cannot remove. The alignment measures each frame's skew
(how much further the bottom row moved than the top) separately from rotation;
treating skew as rotation made the two corrections fight. One sensor readout
time is fitted for the whole clip from how the skew follows the camera speeding
up and slowing down, and each row is shifted to where the camera was at the
frame's mid-time, predicted from the precisely measured camera path. Skew the
model misses (vibration faster than the frame rate) is measured directly and its
fast part removed too, so clips without wobble are left unchanged. The row
shifts are limited to 1% of the frame size, which auto-crop reserves.

With auto-crop enabled, the outer 8% of each edge is cropped and rescaled to the
original output dimensions. Corrections are limited so every pixel in that
retained area samples valid source data, which avoids mirrored-edge artifacts.
Large shakes may therefore receive less correction.
Turning auto-crop off retains the full frame and uses mirrored edge pixels.
Motion analysis and the combined warp/crop/resample pass are spread across all
CPU cores. On a 32-core test machine, a 16-second 4K clip exports in about 25 s
and a 51-second 4K clip in about 66 s. Progress shows analysis as the first
30%.

A `MediaStreamSource` feeds the rendered frames and their retimed timestamps/durations
to Windows' H.264/AAC MP4 encoder. For slow motion, PCM audio uses the correspondingly
retimed sample clock so it stays aligned with video; no pitch correction or frame
interpolation is applied. Only a few full-size frames are held in memory, not the
entire clip. The decoding bindings
([Vortice.MediaFoundation](https://github.com/amerkoleci/Vortice.Windows), MIT)
and their managed dependencies ship automatically with the app on x64 and
ARM64. There are no separate executables, native codec bundles, PATH settings,
or user-provided executable paths. New dependency notices are shipped in
`Assets/VIDEO-STABILIZATION-NOTICES.txt`.

## Limitations

This is a basic, two-pass, translation/rotation stabilizer for handheld
movements, not an action-camera/gyro stabilizer. With auto-crop off, mirrored
edges can be noticeable; severe shake, large rotations, severe rolling-shutter skew and large moving foreground
subjects may not improve. Motion blur recorded in the source cannot be removed:
once the shake is gone, frames that were blurred by it stand out more. Review the copy before keeping
it. There is no before/after preview or adjustable strength.

Inputs must be decodable by Windows' installed media support; standard
H.264/AAC MP4 works without any additional codec installation. Unsupported
formats, odd-sized decoded frames and changing-resolution streams fail with an explicit error rather
than silently exporting an unstabilized copy. This feature does not prompt
users to install codecs or third-party tools.

Output is 8-bit H.264 at the source's bitrate or 0.3 bits per pixel, whichever is
higher (up to 160 Mbit/s), so the encoder does not visibly soften frames between
keyframes. It retains
the source's even frame dimensions, nominal frame rate,
pixel aspect ratio and rotation metadata. Audio is re-encoded to AAC at
192 kbit/s and 48 kHz, mono or stereo. Subtitles, additional tracks, HDR fidelity,
and arbitrary metadata embedded in the source container are not preserved.
Descriptive metadata is collected into a filtered XMP sidecar, as described above;
unknown container-specific properties are not copied. Keep the original for archival purposes.

## Diagnostics log

PhotoLibrarian writes a diagnostic log to
`%LOCALAPPDATA%\PhotoLibrarian\Logs\PhotoLibrarian.log` (rolled over to
`PhotoLibrarian.previous.log` at 5 MB). Logging runs on a background thread so
it never blocks the UI. Stabilization records its settings, analysis time and
finished file size. The player records every open (file size and last-write time),
open, playback-state and failure events (error, HRESULT, position, and whether the
file changed since it was opened), along with video thumbnail requests and
watched-folder refreshes so a failure can be correlated with other activity.
If playback fails, the player logs the details and automatically reopens the
video once, resuming from the failure position. A second failure shows the error
in the status bar. Include this log when reporting a playback problem.

Videos are played through an ordinary file handle that shares read, write and
delete access, not through a `StorageFile` stream. The `StorageFile` stream holds an
opportunistic lock; when Windows Search, antivirus or the thumbnail provider
opened a freshly exported file, Windows broke that lock and closed the player's
handle, and playback stopped with `0x80070323` ("the oplock is now broken").

## Options investigated

Reviewed against upstream documentation/source on October 22, 2026:

| Option | License considerations | Decision |
|---|---|---|
| Windows Media Foundation + an integrated rigid-motion stabilizer | Windows codecs are platform components. Vortice.MediaFoundation and its Vortice/SharpGen managed dependencies are MIT. | Selected: no downloads, extra installs or native codec distribution; the app owns motion estimation and smoothing. |
| [Windows video stabilization effect](https://learn.microsoft.com/en-us/windows/win32/medfound/video-stabilization-mft) | Windows platform component. | Investigated with `MediaTranscoder`; on the test host it encoded successfully but did not meet the measurable shake-reduction check. Not used as a success-shaped fallback. |
| [FFmpeg deshake](https://ffmpeg.org/ffmpeg-filters.html#deshake) | [Filter source](https://github.com/FFmpeg/FFmpeg/blob/master/libavfilter/vf_deshake.c) is LGPL-2.1-or-later; the complete executable's license depends on build options, and builds with libx264 are GPL. | Useful motion-estimation ideas, but requiring users to install a command-line tool is unacceptable. Not invoked or shipped. |
| [vid.stab](https://github.com/georgmartius/vid.stab) | [Current upstream](https://github.com/georgmartius/vid.stab/blob/master/LICENSE) is LGPL-2.1-or-later; releases through 1.1.2 were GPL. | Strong candidate for a bundled two-pass L1-optimal camera path implementation; requires native x64/ARM64 builds and LGPL redistribution/relinking review. |
| [OpenCV videostab](https://docs.opencv.org/4.13.0/d5/d50/group__videostab.html) | [OpenCV](https://github.com/opencv/opencv/blob/4.x/LICENSE) and [OpenCvSharp](https://github.com/shimat/opencvsharp/blob/master/LICENSE) are Apache-2.0; bundled third-party notices still need review. | The native module includes RANSAC estimation and `TwoPassStabilizer`. `LpMotionStabilizer` requires the separately enabled CLP dependency; stock builds without CLP throw instead of providing L1 smoothing. OpenCvSharp's [managed helper](https://github.com/shimat/opencvsharp/blob/master/src/OpenCvSharp/Modules/videostab/CvVideoStab.cs) only exposes one-pass Gaussian filtering and materializes all input/output frames. A custom native bridge is required for the two-pass API. |
| [Gyroflow](https://github.com/gyroflow/gyroflow) | [GPL-3.0](https://github.com/gyroflow/gyroflow/blob/master/LICENSE) | Gyro-assisted stabilization needs compatible motion data/lens profiles and is beyond this basic feature. |

A native OpenCV 4.13 x64 prototype was built with the contrib `videostab`
module and run on a local handheld clip through OpenCV's Media Foundation
backend. At 960x540 analysis resolution, RANSAC rigid-motion estimation plus
two-pass Gaussian path smoothing reduced measured frame-to-frame translation
acceleration from 0.771 px/frame² to 0.220 at radius 15 and 0.180 at radius 30.
Angular acceleration fell from 0.00114 deg/frame² to 0.000227 and 0.000191,
respectively. These are motion-estimator metrics, not a perceptual quality
assessment or a full-resolution encoded export.

The native `TwoPassStabilizer` resets its frame source after the motion pass.
It retains per-frame motion and correction matrices, but keeps only a bounded
frame cache (twice the radius plus one), which supports a reduced-resolution
analysis pass followed by a second full-resolution pass in the existing encoder
pipeline. This avoids the all-input/all-output-frame memory behavior of the
managed `CvVideoStab.Stabilize` helper. The first tested build had
`WITH_CLP=OFF`; calling `LpMotionStabilizer` without CLP throws, so those video
measurements use Gaussian smoothing rather than L1 path optimization. A
separate synthetic-motion smoke test with `WITH_CLP=ON`
successfully ran `LpMotionStabilizer` on x86. OpenCV 4.13's `opencv_videostab`
module was also cross-built with CLP for ARM64, but the ARM64 binary could not
be run on this x64 host. The synthetic smoke test confirms solver wiring only;
it does not demonstrate improved stabilization on real footage.

This is a feasibility result, not an app dependency or a production replacement.
The CLP-enabled x86 and ARM64 test builds required more than the MSVC toolsets:
vcpkg, the `coin-or-clp` package and its transitive COIN-OR/math/build
dependencies, OpenCV 4.13 plus `opencv_contrib`, and CMake configuration for
each target. OpenCV's default CMake configuration initially mistook the ARM64
target for the x64 host; the successful cross-build used a toolchain file that
sets `CMAKE_SYSTEM_PROCESSOR=ARM64`. A production bridge still needs
reproducible x64, ARM64 and x86 builds/tests, an audit of all bundled licenses
and notices, and package-size measurements. CLP is EPL-2.0 licensed and brings
native dependencies that also need to be distributed and reviewed. No OpenCV,
CLP or native binary has been added to the app. The Apache-2.0 OpenCV license
is simpler for this MIT application than `vid.stab`'s LGPL terms, but this
prototype has not resolved the production integration, packaging, or quality
concerns.

The current motion estimator is implemented in this repository, not copied from
FFmpeg, vid.stab, OpenCV or Gyroflow. PhotoLibrarian remains MIT licensed.

## Developer checks

Run:

```powershell
dotnet run --project src\PhotoLibrarian.Tests -p:Platform=x64 -- -class PhotoLibrarian.Tests.VideoStabilizationTests
```

The tests generate video/audio fixtures with Windows' own media APIs and run
without environment variables or external programs. They measure at least
20% reduction in central temporal differences, check audio/silent clips,
profile/rotation settings, path safety, original preservation, output races,
errors and cancellation cleanup. Natural-texture coverage includes subpixel
translation, rotation and an independently moving foreground. Planner tests
cover a fast pan beyond the fine search window (followed without jumps),
bridging short tracking dropouts, and preserving linear pans at clip ends. Workflow tests
cover the separate video ribbon, descriptive metadata policy, immediate single-file
indexing, grid reveal/selection after closing playback, refresh and navigation,
and an export outside the current folder/search.

An opt-in `VideoFileRegressionTests` case accepts a local camera clip through
`PHOTOLIBRARIAN_VIDEO_FIXTURE`. It exercises decoding, tone/rotation preparation,
stabilization and trimming, verifies the source hash, timestamp and sidecar, and
places all outputs in a temporary directory. This catches codecs that negotiate
their actual nominal range only with the first decoded sample (for example,
full-range HEVC initially advertised as limited range). The reader primes that
sample before constructing encoder descriptors and retains it for delivery;
genuine range changes after decoded samples begin remain unsupported errors.

Library refreshes retain thumbnails for unchanged files instead of clearing all
video previews after an export. Thumbnail provider and UI-decode waits honor
cancellation and a per-item timeout so one stalled operation cannot indefinitely
block the queue; failures are logged and loading indicators are cleared on the
UI thread. Playback releases old media sources and ignores obsolete open requests.
