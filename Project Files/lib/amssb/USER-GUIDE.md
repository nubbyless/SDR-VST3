# AM / SSB Broadcast Processor - User Guide

## 1. Overview

This plugin prepares a mono or stereo broadcast program signal for AM or SSB transmission. It combines cleanup, level control, EQ with independent high-pass and low-pass filters, multiband compression, presence shaping, pre-emphasis, bandwidth limiting, main limiting, soft clipping, final peak limiting, and metering. Bandwidth mode presets are provided for SSB and AM operation.

The interface is split into two areas:

- **Top row**: always visible controls and per-stage meters.
- **Lower panel**: tabbed sections for EQ, compressor, final peak/output controls, reverb, and AM controls.

---

## 2. Signal chain order

Audio flows through the plugin in this order:

1. **Input Gain**
2. **Sidechained Parallel Reverb Wet Blend**
3. **Rumble High-Pass Filter / Low Cut**
4. **Noise Gate / Downward Expander**
5. **AGC Leveler**
6. **7-Band Parametric EQ with independent High-Pass and Low-Pass filters**
7. **4-Band Multiband Compressor**
8. **Presence Trim**
9. **De-Esser**
10. **Aural Exciter + Big Bottom**
11. **NRSC Pre-Emphasis**
12. **Bandwidth Low-Pass Filter / High Cut**
13. **Main Lookahead Limiter**
14. **Soft Clipper**
15. **Output Gain**
16. **Final Peak Limiter**
17. **Output Meters**

### What each stage does

#### 1. Input Gain
Sets the level entering the processing chain. Use this first to place the signal at a healthy operating level before gate, AGC, EQ, and limiting.

#### 2. Sidechained Parallel Reverb Wet Blend
Adds a mild plate-style reverb in a sidechained parallel path with the dry signal. The dry path is unchanged; only the wet component is blended in. The reverb happens before the cleanup, EQ, compression, and limiter stages so it can be controlled by the rest of the chain.

#### 3. Rumble High-Pass Filter / Low Cut
Removes sub-audio rumble, wind noise, turntable rumble, and low-frequency handling noise. Higher values remove more low end.

#### 4. Noise Gate / Downward Expander
Reduces gain during quiet passages using a gentle 2:1 downward expander with a capped attenuation range. The defaults (-47.5 dB threshold, -10 dB range, 40.2 ms attack, 256 ms release, 208 ms hold) are tuned for speech so syllables are not chopped and the AGC does not pump. Attack controls how quickly it closes (lower = more aggressive), Release how quickly it opens, Hold bridges short pauses between words, and Range sets the maximum attenuation. For more noise reduction, lower the threshold toward the noise floor or widen Range to -18 to -24 dB while keeping a slower Attack.

#### 5. AGC Leveler
Provides slower automatic level control to keep general loudness consistent. It is not the main peak limiter. Use it for level consistency, then use the limiter for peak control.

#### 6. 7-Band Parametric EQ
Shapes tone with seven independent peaking bands. Each band has its own frequency, gain, Q, and on/off switch. Separate high-pass and low-pass filters run before and after the bands. The EQ graph shows the combined response, the live spectrum, and colored dots for the filter frequencies.

#### 7. 4-Band Multiband Compressor
Compresses four frequency regions independently. This is useful for controlling bass buildup, body, presence, and air without one band affecting all others. Each band has threshold, ratio, attack, release, makeup gain, and gain-reduction metering.

#### 8. Presence Trim
A narrow peaking filter after the compressor. Use it for final vocal intelligibility shaping without going back into the main EQ.

#### 9. De-Esser
Split-band sibilance control after the presence trim. Splits the signal at **Split Freq**, detects high-band level, and reduces only the high band when it exceeds **Thresh** using **Ratio**, **Attack**, and **Release**. The **GR** readout shows current gain reduction. Controls are in the De-Esser box on the right side of the Peak Limiter / Output tab.

#### 10. Aural Exciter + Big Bottom
Two independent Aphex-style enhancers, on by default with the **Male Speech** preset, in the **Aural Exciter + Big Bottom** box on the **FX** tab.

**Aural Exciter** leaves the dry path untouched and adds a small amount of harmonically enriched signal from a tunable high-pass sidechain. **Tune** sets the sidechain corner frequency, **Drive** sets sidechain boost, **Harmonics** sets saturation amount, **Timbre** blends even and odd harmonics, **Null Fill** compensates for the presence dip near Tune, **Peaking** accents the Tune edge and boosts sidechain level, **Mix** sets the amount added back, and **Density High** emphasizes low-level harmonic detail. The dB readout shows the added harmonic level.

**Big Bottom** leaves the dry path untouched and adds dynamically compressed low frequencies from a tunable low-pass sidechain to increase perceived bass without large peak increases. **Tune** sets the bass corner frequency, **Drive** sets sidechain boost, **Mix** sets the amount added back, **AutoTrace** adapts the compression threshold to program level, and **Phase** changes the phase relationship of the added low band. The **GR** readout shows low-band gain reduction.

#### 11. NRSC Pre-Emphasis
When enabled, applies 75 microsecond pre-emphasis. Use this only when the transmitting chain expects pre-emphasized audio.

#### 12. Bandwidth Low-Pass Filter / High Cut
Limits the upper bandwidth of the signal. This is controlled directly by the **High Cut** slider and by the selected bandwidth mode preset. In **Custom**, High Cut remains fully manual up to 20 kHz.

#### 13. Main Lookahead Limiter
This is the primary peak limiter. It watches ahead in time and reduces gain before peaks reach the ceiling. It has lookahead, attack, release, and ceiling controls, and reports gain reduction on the **Main Limiter Gain Reduction** meter.

#### 14. Soft Clipper
Softly rounds peaks near the ceiling. This is gentler than hard clipping and can reduce the harshness of sudden transients.

#### 15. Output Gain
A final level trim after the main limiter and soft clipper. Raising this after limiting can push the signal into the final peak limiter, so watch the **Peak Clamp** meter.

#### 16. Final Peak Limiter
This is a last-resort safety clamp, not the main limiter.

- In **SSB** and **Custom**, it clamps both positive and negative peaks symmetrically at the ceiling.
- In **AM** (the 3k, 5k, and 6k audio presets), the AM peak controller uses a reference of 80% of the ceiling, allowing positive peaks up to the preset limit while holding negative peaks at the negative limit. Adjust those limits with **AM Pos Limit** and **AM Neg Limit** in the **AM Controls** tab.

If this stage is working often, reduce Output Gain or Input Gain, or lower the threshold/level earlier in the chain.

#### 17. Output Meters
The **Metering** group shows the full combined signal path. The individual top-row groups also show local meters for their own stage.

---

## 3. Preset functions

### Mode presets

The **Mode** control selects bandwidth and final peak-limiting behavior.

- **SSB 2.5 kHz**
  - Sets Low Cut to 50 Hz and High Cut to 2.5 kHz.
  - Uses symmetric final peak limiting.

- **SSB 3.5 kHz**
  - Sets Low Cut to 50 Hz and High Cut to 3.5 kHz.
  - Uses symmetric final peak limiting.

- **SSB 4.5 kHz**
  - Sets Low Cut to 50 Hz and High Cut to 4.5 kHz.
  - Uses symmetric final peak limiting.

- **AM 3k / 6k RF**
  - Sets Low Cut to 50 Hz and High Cut to 3 kHz audio.
  - Uses asymmetric final peak limiting and gives 6 kHz RF bandwidth.

- **AM 5k / 10k RF**
  - Sets Low Cut to 50 Hz and High Cut to 5 kHz audio.
  - Uses asymmetric final peak limiting and gives 10 kHz RF bandwidth.

- **AM 6k / 12k RF**
  - Sets Low Cut to 50 Hz and High Cut to 6 kHz audio.
  - Uses asymmetric final peak limiting and gives 12 kHz RF bandwidth.

- **Custom**
  - Leaves Low Cut and High Cut under manual control.
  - High Cut can be set up to 20 kHz.
  - Uses SSB-style symmetric final peak limiting.
  - Use when you need a non-standard bandwidth.

Selecting an SSB or AM preset immediately updates the visible Low Cut and High Cut sliders. Selecting Custom does not change those sliders.

### Reverb presets

In the **FX** tab:

- Reverb is enabled by default with **Medium Plate** at 15% Mix, Size 45%, Damping 40%, Width 80%.
- The **Preset** drop-down lists the built-in **Small Plate**, **Medium Plate**, and **Bright Plate** presets plus any saved custom presets.
- Selecting a plate preset changes the Mix, Size, Damping, and Width sliders automatically.
- **Save Custom** prompts for a name and stores the current slider settings as a custom preset.
- **Delete Custom** removes the selected custom preset.

Custom reverb presets are stored in:

`Documents\AM-SSB-Broadcast-Processor\reverb-presets.xml`

### FX enhancer presets

In the **FX** tab's **Aural Exciter + Big Bottom** box:

- The **Preset** drop-down lists **Default (Off)**, the built-in **Male Speech** default preset, plus any saved custom presets, each storing all Aural Exciter and Big Bottom controls together.
- **Save Custom** prompts for a name and saves the current settings for both effects; built-in preset names cannot be overwritten.
- **Delete Custom** removes the selected custom preset; built-in presets cannot be deleted.
- **Default (Off)** removes the Male Speech enhancement and resets both effects to their neutral values.

The built-in **Male Speech** preset is a mild starting point for broadcast voice:

| Control | Setting |
|---|---|
| Aural Exciter | On |
| Tune | 2800 Hz |
| Drive | 40% (7.2 dB internal) |
| Harmonics | 35% |
| Timbre | 35% |
| Null Fill | 55% |
| Peaking | 15% |
| Mix | 12% |
| Density High | Off |
| Big Bottom | On |
| Tune | 105 Hz |
| Drive | 33% (4.0 dB internal) |
| Mix | 25% |
| AutoTrace | On |
| Phase | Off |

Custom enhancer presets are stored in:

`Documents\AM-SSB-Broadcast-Processor\enhancer-presets.xml`

Custom presets are shared across all transmit profiles so any profile can pick them; the selected preset name and FX settings are saved per transmit profile in ThetisVST's `vst_chains_tx_<profile>.json`.

### Full plugin presets

Full state saving is handled by the host application's preset or automation system. Reverb presets and mode presets are built into this plugin; other settings should be saved as host presets.

---

## 4. Top-row controls

### Processor

- **Mode**: Selects an SSB bandwidth preset, an AM audio-bandwidth preset, or Custom.
- **Input Gain**: Input level into the processing chain.
- **Low Cut**: Rumble high-pass frequency.
- **High Cut**: Bandwidth low-pass frequency.
- **NRSC Pre-emphasis (75 us)**: Enables broadcast pre-emphasis.
- Local meters: Input Peak and Input RMS.

### Noise Gate / Expander

- **Enable gate / expander**: Turns the gate on or off.
- **Threshold**: Level below which attenuation begins.
- **Range**: Maximum amount of attenuation applied.
- **Attack**: How quickly the gate closes.
- **Release**: How quickly the gate opens.
- Local meters: Gate Peak and Gate Gain Reduction.

Suggested starting point: set threshold just below the quietest wanted speech level, then adjust range until background noise is reduced without clipping words.

### AGC Leveler

- **Enable AGC leveler**: Turns AGC on or off.
- **Target**: Desired level the AGC works toward.
- **Attack**: How quickly gain is reduced when the signal is hot.
- **Release**: How quickly gain is restored.
- Local meters: AGC Peak and AGC Gain Reduction.

Use slower attack and release for natural speech leveling. Avoid using AGC as a replacement for the main limiter.

### Lookahead Limiter

- **Main Ceiling**: Maximum peak level allowed by the main limiter.
- **Lookahead**: How far ahead the limiter scans for peaks.
- **Attack**: How quickly limiting is applied.
- **Release**: How quickly limiting recovers.
- Local meters: Pre-Limit, Main Limiter Gain Reduction, Final Peak, and Peak Clamp.

Suggested starting point: leave lookahead around 3 ms, attack fast, and release moderate. Watch Main Limiter Gain Reduction: light occasional movement is normal; constant heavy reduction means the earlier stages are too hot.

### Metering

The combined Metering group shows the full signal path:

- **Input Peak**: Peak at plugin input.
- **Gate Peak**: Peak after gate.
- **Gate Gain Reduction**: Gate/expander gain reduction.
- **AGC Peak**: Peak after AGC.
- **AGC Gain Reduction**: AGC gain reduction.
- **EQ Peak**: Peak after EQ.
- **Pre-Limit**: Peak immediately before the main limiter.
- **Final Peak**: Peak at the plugin output.
- **Main Limiter Gain Reduction**: Main lookahead limiter gain reduction.
- **Input RMS**: Average input level.
- **Output RMS**: Average output level.
- **AM Mod**: Peak percentage of the AM reference; 100% is the negative peak limit and 125% is the default positive peak limit. Reads 0 in SSB and Custom modes.
- **Peak Clamp**: Shows CLIP when the final peak limiter clamps a sample.

Meter bars hold the highest recent level briefly and fall slowly; numeric readouts follow the displayed level so fast peaks remain readable. These meters are operational indicators, not a substitute for a compliance analyzer.

---

## 5. Lower panel controls

### EQ tab

- **Enable**: Enables or bypasses the entire EQ section.
- **Graph**: Shows the combined EQ curve, a live spectrum line, a fading hold shadow, and colored dots for the filter frequencies.
- **Spectrum History Enable**: Turns the shadow on or off. Hold sets how long the shadow stays at a peak before fading. Fill Color and Line Color set the decay shadow colors; Off hides a color layer.
- **Bands 1-7**:
  - On/Off: Enables that peaking EQ band.
  - Freq: Center frequency.
  - Gain: Boost or cut amount in dB.
  - Q: Bandwidth from 0.025 to 40; higher Q is narrower.
- **Enable High Pass / Enable Low Pass**: Independent filters below the seven EQ bands, each with On, Freq, and Q. Both are enabled by default at 39 Hz / Q 0.675 (high pass) and 16.6 kHz / Q 0.882 (low pass). The high pass runs before the peaking bands; the low pass runs after them. The graph marks their frequencies with pink **H** and purple **L** dots.

Typical use: High Pass for rumble control, bands 1-7 for tonal shaping, and Low Pass for final occupied-bandwidth control.

### Compressor tab

- **On**: Enables or bypasses the multiband compressor.
- **Xover 1 / 2 / 3**: Crossover frequencies between the four bands.
- **Band 1 Low / 2 Body / 3 Presence / 4 Air**:
  - On/Off: Enables compression for that band.
  - Thresh: Level where compression starts.
  - Ratio: Amount of compression.
  - Attack: How quickly compression starts.
  - Release: How quickly compression recovers.
  - Makeup: Output trim for that band.
  - Gain Reduction: Gain reduction for that band.

Typical use: use gentle ratios for speech, then increase ratio only on bands that need tighter control.

### Peak Limiter / Output tab

- **Enable soft clipper**: Turns the soft clipper on or off.
- **Presence Freq**: Frequency of the post-compressor presence trim.
- **Presence Gain**: Boost or cut for the presence trim.
- **Presence Q**: Width of the presence trim.
- **Soft Clip Knee**: How gradually soft clipping begins.
- **Output Gain**: Final level trim after the main limiter and soft clipper.
- **De-Esser** (right box):
  - On: Enables or bypasses split-band sibilance reduction.
  - Split Freq: Crossover frequency between the untouched low band and the reduced high band.
  - Thresh: High-band level where reduction begins.
  - Ratio: Strength of high-band reduction.
  - Attack / Release: How quickly reduction is applied and recovered.
  - GR: Gain reduction applied to the high band.

Use this tab mainly for final tone and peak shaping. Engage the De-Esser if "ess" and "sh" sounds remain harsh after EQ and compression. If **Peak Clamp** lights often, reduce Output Gain or Input Gain.

### AM Controls tab

- **AM Pos Limit**: Positive final peak ceiling in AM mode, relative to the AM reference (default 125%).
- **AM Neg Limit**: Negative final peak ceiling in AM mode, relative to the AM reference (default 100%).
- **Phase Reverse**: Inverts polarity for AM asymmetry experiments.

All three AM bandwidth presets (3k / 6k RF, 5k / 10k RF, and 6k / 12k RF) select AM mode, so these asymmetric final limits and the AM modulation meter are active. The AM reference is 80% of the main ceiling; the default 125% positive limit can reach the main ceiling while the 100% negative limit stays 20% below it. SSB and Custom presets use symmetric final peak limiting. Use this tab for AM-specific final peak shaping.

### FX tab

**Reverb box**

- **Enable reverb**: Turns reverb on or off.
- **Preset**: Selects Small Plate, Medium Plate, Bright Plate, or any saved custom preset.
- **Mix**: Wet/depth amount.
- **Size**: Reverb tail length and space.
- **Damping**: High-frequency absorption; more damping is darker.
- **Width**: Stereo spread of the reverb tail.
- **Save Custom**: Prompts for a name and saves the current reverb settings.
- **Delete Custom**: Deletes the selected custom reverb preset.

Use low Mix values for broadcast voice. Reverb should add space without reducing intelligibility.

**Aural Exciter + Big Bottom box**

- **Preset**: Selects **Default (Off)**, the built-in **Male Speech** default preset, or a saved custom preset storing both effects together.
- **Save Custom / Delete Custom**: Saves or deletes a custom enhancer preset.
- **Aural Exciter** enable toggle (EX): Turns the harmonic exciter on or off.
- **Tune**: Sidechain high-pass corner frequency (700 Hz to 7 kHz).
- **Drive**: Sidechain boost (0 to 100%, mapping to 0 to 18 dB internally).
- **Harmonics**: Saturation amount for generated harmonics.
- **Timbre**: Blends even and odd harmonics (0% even, 100% odd; Male Speech default 35%).
- **Null Fill**: Fills the presence dip near Tune (0% deepest dip, 100% filled/boosted; Male Speech default 55%).
- **Peaking**: Accents the Tune edge and adds up to +6 dB of sidechain boost (Male Speech default 15%).
- **Mix**: Amount of harmonic signal added back.
- **Density High**: Emphasizes low-level harmonic detail.
- **Big Bottom** enable toggle (BB): Turns the bass enhancer on or off.
- **Tune**: Sidechain low-pass corner frequency (40 to 400 Hz).
- **Drive**: Sidechain boost (0 to 100%, mapping to 0 to 12 dB internally).
- **Mix**: Amount of compressed low band added back.
- **AutoTrace**: Adapts the compression threshold to program level.
- **Phase**: Changes the phase relationship of the added low band.

Both effects are on by default with the Male Speech preset (Exciter Mix 12%, Big Bottom Mix 25%). Use modest Mix settings to add presence and bass weight without hurting intelligibility or raising peak levels.

---

## 6. Recommended setup workflow

1. Select the correct **Mode** preset first: SSB bandwidth, AM audio/RF bandwidth, or Custom.
2. Set **Input Gain** so the Input Peak meter is healthy without slamming the gate or limiter.
3. Confirm **Low Cut** and **High Cut**; adjust them manually only in Custom.
4. Adjust the **Noise Gate** only enough to reduce noise between phrases.
5. Adjust **AGC** for consistent speech level.
6. Shape tone with the **EQ** tab, including its independent High Pass and Low Pass filters.
7. Control problem frequency ranges with the **Compressor** tab.
8. Add small **Presence Trim** if speech needs more clarity.
9. On the **FX** tab, add mild **Aural Exciter** and/or **Big Bottom** if desired.
10. Enable **NRSC Pre-emphasis** only if the transmitter chain expects it.
11. Add mild **Reverb** if needed.
12. Set the **Main Ceiling** and verify occasional, not constant, **Main Limiter Gain Reduction**.
13. Set **Output Gain** last.
14. Confirm that **Peak Clamp** is not lighting during normal program material.

---

## 7. Common symptoms

| Symptom | Likely cause | What to adjust |
|---|---|---|
| Constant Main Limiter Gain Reduction | Signal too hot before limiter | Lower Input Gain, AGC Target, EQ gain, compressor makeup, or Output Gain |
| Peak Clamp lighting | Output stage exceeds final limits | Lower Output Gain or Input Gain |
| Gate chops words | Threshold too high or attack too fast | Lower threshold or slow attack |
| Background noise rises between words | Gate range too low or threshold too low | Increase range or raise threshold slightly |
| Sound is dull | High Cut too low or EQ cut too much | Raise High Cut within required bandwidth or restore EQ high end |
| Sound is harsh | Too much presence, reverb brightness, or limiting | Reduce Presence Gain, use darker reverb, or reduce Input Gain |
| AM modulation meter very high | Positive/negative peaks near AM limits | Lower Output Gain or reduce AM Pos Limit / AM Neg Limit aggressiveness |

---

## 8. Help

Use this guide for a quick reminder of stage order, preset behavior, and control meanings.
