# RADE / FreeDV Reporter update handoff

Status: implemented. Native `rade.lib` and the Release x64 solution build have been
rebuilt successfully. Hardware/runtime behavior checks remain pending.

## Objective

Bring the RADE/FreeDV and FreeDV Reporter features in this repo up to the upstream
[`sv1eia/Thetis-RADE` `v2.10.3.22`](https://github.com/sv1eia/Thetis-RADE/releases/tag/v2.10.3.22)
level, without importing unrelated Thetis fork changes (HL2, WDSP/VST, and other
console divergence).

## Implementation status

- Synced the V2 native RADE sources and rebuilt `rade.lib` / `rade.pdb`.
- Merged the V2 callsign codec, ChannelMaster exports, display/meter updates,
  setup controls, reporter changes, and `RadeConventions`.
- Preserved local EOO/tail-chop, VST/bypass, RX AF-gain, and local version metadata.
  `console.cs` and `audio.cs` were left unchanged because the upstream changes there
  were comment-only or belonged to an absent bypass block.
- Updated both UI defaults and fresh-profile database defaults to V2 (`1`). Existing
  saved profile values are not migrated, so existing V1 selections remain V1.
- The local `build_radae_c.bat` points at an absent VS18 BuildTools path; the native
  project was built with VS18 Community MSBuild instead.
- Solution build completed with no errors and no `git diff --check` whitespace
  errors. Runtime/on-air validation has not been performed.

## Current baseline

- Repo: `C:\Users\W4YNY\Documents\thetisvst` (branch `master`, HEAD `c5c394a3`).
- Upstream target: `v2.10.3.22`, commit `bcf986d64a51f152fafb0b14e1f38756c5aa21d3`.
- Full upstream clone available at:
  `C:\Users\W4YNY\AppData\Local\Temp\opencode\Thetis-RADE-upstream`.
- Current RADE integration is approximately upstream `v2.10.3.21` plus local fixes,
  not an old baseline. It already has V1/V2 protocol selection, per-RX live version
  switching, and the initial V2 native sources.
- Existing local RADE/FreeDV handoff: `FREEDV_HANDOFF.md`.

## Upstream changes to port

Relevant commits after the approximate `.21` baseline:

1. `07740f1` - V2 auxiliary BPSK data-symbol channel, float `rade_snrdB_3k_est`,
   `rade_version_minor()` / minor API version. This is a prerequisite for the V2
   callsign channel.
2. `5309e58` - main update:
   - FreeDV 3.0 streamed LDPC callsign on V2, up to 32 characters.
   - Mode convention: V2 uses DIGU on all bands; V1 uses DIGL below 10 MHz except
     60 m. Shared rule also fixes 30 m.
   - New installations start on V2 in the UI defaults.
   - V2 receiver: off-tune acquisition veto, clock-drift tracking, non-finite input
     guard, lower CPU load.
   - Tune UP / Tune DOWN indicator in the RADE callout.
   - V2 TX band-pass filter and V2 TX scale `0.66 -> 0.72`.
   - FreeDV Reporter: sideband reporting/display, TLS default, server-refused
     callsign reporting, callsign validation, double-click tuning that also picks
     RADE version and sideband.
   - Tooltips, ReadMe, NOTICE, release notes.
3. `a55f3e9` - RADE user guide PDF update (`v1.2 -> v1.6`), documentation only.
4. `bcf986d` - release notes only; no code changes needed for target version metadata
   unless matching upstream docs.

## Port plan

### 1. Native `radae_c` library

Sync/adapt these files from upstream `v2.10.3.22`:

- `Project Files/lib/radae_c/src/radc_acq_v2.h`
- `Project Files/lib/radae_c/src/radc_api.c`
- `Project Files/lib/radae_c/src/radc_const_v2.h`
- `Project Files/lib/radae_c/src/radc_demod_v2.c`
- `Project Files/lib/radae_c/src/radc_demod_v2.h`
- `Project Files/lib/radae_c/src/radc_rx_v2.c`
- `Project Files/lib/radae_c/src/radc_rx_v2.h`
- `Project Files/lib/radae_c/src/radc_tx_v2.c`
- `Project Files/lib/radae_c/src/radc_tx_v2.h`
- `Project Files/lib/radae_c/src/rade_api.h`

Key API additions to expect:

- Auxiliary data-symbol TX/RX APIs for V2 (`rade_tx_set_data_symbol` /
  `rade_rx_get_data_symbol` plus V2 equivalents).
- `rade_version_minor()`, `rade_clock_offset_ppm()`, `rade_mistune()`.
- `RADE_NO_TX_BPF` open flag and V2 TX BPF; V2 TX scale `0.72`.
- V2 RX acquisition/timing/AGC/BPF/stats fields required by `radae.c`.

Weight/data headers do not change upstream.

### 2. Rebuild prebuilt `rade.lib`

This repo commits prebuilt artifacts:

- `Project Files/lib/radae_c/build/x64/Release/rade.lib`
- `Project Files/lib/radae_c/build/x64/Release/rade.pdb`

`release.yml` only runs MSBuild on the solution and does not rebuild `radae_c`.
After syncing the native sources, rebuild with:

```powershell
Project Files/lib/radae_c/msvc/build_radae_c.bat
```

Then update the committed `rade.lib` / `rade.pdb` as required by the ChannelMaster
link path. Confirm the script/toolset environment on the build machine (VS18
BuildTools, v145 toolset) before committing.

### 3. FreeDV 3.0 V2 text/callsign codec

From `5309e58`:

- Update `Project Files/lib/freedv_text/commit_pin.txt`.
- Add `Project Files/lib/freedv_text/v2/` files:
  - `HRA_56_56.h`
  - `audio_spin_mutex.h`
  - `freedv_sanitizers.h`
  - `ldpc_code.h`
  - `rade_text_v2.cpp`
  - `rade_text_v2.h`
- Add the new `.cpp` and include paths to `ChannelMaster.vcxproj`. Existing project
  paths already include `../../lib/freedv_text/src`; add the V2 location where
  upstream does.
- Preserve the license header/NOTICE attribution from upstream (BSD-2-Clause
  FreeDV text codec, modified by SV1EIA).

### 4. ChannelMaster integration

Port upstream `radae.c` / `radae.h` changes, adapted onto current local code:

- Include `rade_text_v2.h`; create/destroy TX and per-RX V2 text codec instances.
- Add V2 callsign generation on TX and per-RX reset on sync loss, protocol switch,
  or MOX/reception gaps.
- Route V2 callsign through the per-frame data symbol; keep raw
  `SetRadaeTxDataSymbol`/`GetRadaeRxDataSymbol` as fallback when no callsign is set.
- Raise remote/own callsign buffers to 33 bytes (32 chars + NUL); keep V1 sending
  first 8 characters.
- Add `GetRadaeMistune`, feature logging (`SetRadaeFeatureLog`), float SNR handling,
  clock offset stats, and V2 TX BPF/scale behavior.
- Update `radae.h` exports and any `radae.c` wrappers needed by `cmaster.cs`.
- Keep ChannelMaster project source/include additions aligned with upstream diff.

### 5. C# interop and mode/version behavior

Files: `cmaster.cs`, `console.cs`, `setup.cs`, `setup.designer.cs`,
`console.Designer.cs`, `audio.cs`.

- Add P/Invokes/exports for `SetRadaeTxDataSymbol`, `GetRadaeRxDataSymbol`,
  `GetRadaeMistune`, `SetRadaeFeatureLog`, and
  `RADAE_CALLSIGN_BUFFER = 33`.
- Add `RadeConventions.cs` under `Project Files/Source/Console/FreeDVReporter/`
  and explicitly include it in `Thetis.csproj` (project has
  `EnableDefaultCompileItems=false`).
- Use `RadeConventions.ModeFor(...)` and `SidebandOf(...)` for setup/console/reporter
  mode handling:
  - V2: DIGU on all bands.
  - V1: DIGL below 10 MHz except 60 m, DIGU otherwise.
  - Another station's reported sideband overrides convention when tuning.
- Change setup/console defaults to V2 for new installations where upstream does:
  default combo text/selection for RX1/RX2 version selectors and any persisted
  default initialization path.
- Version combo changes should detect actual protocol changes
  (`GetRadaeProtocolV2` vs new value), push `SetRadaeProtocolV2`, update mirror
  controls, apply mode via the shared convention, and notify reporter.
- Update setup controls: TLS checkbox (default on), callsign max length 32,
  validation/tooltips, and hidden developer feature-log checkbox if ported.
- Adapt `audio.cs` comments/state symmetry without dropping local TX bypass and
  EOO/tail-chop behavior.

### 6. Display / overlay

Files: `display.cs`, `MeterManager.cs`.

- Make `RADAE_CALLSIGN_BUFFER` 33 chars for owner/remote callsign displays.
- Add shrink-to-fit and left-extension for long callsigns with prefix/suffix.
- Poll `GetRadaeMistune(rx)` when not in sync and show `Tune UP` / `Tune DOWN`
  according to sideband. Keep RADE overlay rendering compatible with local display
  changes.

### 7. FreeDV Reporter

Port Reporter changes while preserving existing local divergence:

- `FreeDVReporterManager.cs`
  - `SetUseTls(bool)` default true; propagate to RX1/RX2 clients and reconnect.
  - Callsign validation via `RadeConventions.IsCallsign`; only report validated
    remote decoded callsigns.
  - Add sideband to frequency emissions.
  - Subscribe/unsubscribe console mode-change handler to send sideband updates.
  - `TuneToStation(StationInfo)`: ignore while MOX, set RADE version through Setup
    selector (`RADEV1`/`RADEV2`), choose mode using reported sideband else version
    convention, tune VFOA; do not change version if station reports neither.
- `FreeDVReporterClient.cs`
  - Add `Sideband` to station state and wire payloads (`freq_change`, QSY).
  - Default `UseTls = true`; `RxOnlySource`; `Os = "windows"`.
  - Handle server refusal (`ReportingRefused` event, view-only fallback, refusal
    reason), join state, publish state after `connection_successful`, reconnect and
    role handling.
  - Parse reported sideband (`USB`/`LSB`, else empty).
- `FreeDVReporterForm.cs`
  - Add `SB` column after MHz, tooltip, widths/display index, row population.
  - Show refusal warning dialog; view-only handling.
  - Double-click calls `TuneToStation(st)`; QSY dialog shows sideband.
- Add `RadeConventions.cs` and csproj entry as above.

### 8. Docs and version text

Optional/for completeness, take upstream-only documentation changes that belong to
RADE:

- `ReadMe.md`, `NOTICE.md`, `Project Files/lib/radae_c/NOTICE`,
  `Project Files/Source/ReleaseNotes.txt`, `frmAbout.*`, setup tooltips.
- User guide PDF update (`a55f3e9`) if desired.
- Do not import unrelated fork docs/version text.

## Local behavior to preserve

- TX SWR/EOO-safe un-key and tail-chop handshake:
  - `8bb37e89` initial EOO-safe PTT; `d6f934b8` 400 ms adjustment;
    `f4d44a47` revert of the adjustment.
  - Shared path in `audio.cs`, `console.cs`, `radae.c`, `radae.h`.
  - This fix is protocol-agnostic and already applies to both V1 and V2 EOO;
    V1 EOO 1152 samples, V2 EOO 960 samples, V1 NMF 960, V2 NMF 320.
- Local V1/V2 live handle recycling and max-buffer sizing in ChannelMaster.
- VST TX bypass and other local audio/WDSP behavior.
- Existing local FreeDV Reporter changes; do not wholesale replace Reporter files
  over local differences.
- Hidden RADE V1/V2 selector fixes from `f716b301`.
- Local `setup.cs`, `setup.designer.cs`, `console.cs`, `display.cs`,
  `MeterManager.cs`, `Thetis.csproj` differ substantially from upstream; apply
  targeted feature diffs rather than copying upstream files.

## Verification checklist

- Build solution in Release x64 with MSBuild; verify ChannelMaster x64 builds
  against rebuilt `rade.lib` and includes V2 text codec sources.
- V1 regression: DIGL/DIGU rule, EOO callsign (first 8 chars), TX tail/EOO flush,
  dual-RX, tune-to-station.
- V2 regression: DIGU all bands, off-tune veto + Tune UP/DOWN, clock drift tracking,
  non-finite input guard, TX BPF/scale, 32-char streamed callsign over the air,
  callsign reset on MOX/protocol/sync transitions.
- Mode convention checks: below 10 MHz, 60 m exception, 30 m fix, above 10 MHz;
  reported USB/LSB override; version change while not transmitting; MOX guard.
- Reporter checks: TLS default and toggle/reconnect, sideband in outgoing and
  received updates/QSY, station table SB column, callsign validation/refusal
  warning/view-only mode, double-click selects version + sideband + frequency.
- Fresh-settings check: new installs start with V2 selected; existing settings
  remain valid.
- Long callsign display in RADE overlay/meter/callout with prefix/suffix; no
  clipping.
- Docs/license attribution present in updated NOTICE files.

## Resolved implementation notes

- Fresh-profile defaults were updated in both the UI designer and `database.cs`;
  existing profiles keep their saved version selection.
- Local `radae.c` / `radae.h` edits (RX AF gain, EOO/tail-chop, live handle recycling)
  were retained during the merge.
- `build_radae_c.bat` was not changed; native rebuild used VS18 Community MSBuild
  directly.
- Reporter and meter files were merged against local versions, preserving local
  divergence and adding the `.22` features.
