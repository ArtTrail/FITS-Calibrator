# FITS Calibrator User Guide

FITS Calibrator calibrates astronomical light frames with master darks, flats and bias frames, and plate-solves them with ASTAP or StarFix. It can work through a folder of frames you already have, or watch the folder your capture program saves to and process each new frame as it lands, unattended, through the night.

Version 3.0 is a native application for Windows, macOS and Linux. It does not need Python. Its calibration reproduces version 2.x exactly: on a test night, calibrated frames and a saved master were byte-for-byte identical to version 2.2.3's.

---

## Table of Contents

(generated)

---

## 1. Overview

A typical night:

1. On the **Data** tab, choose the folder your light frames arrive in, switch Calibration on and point it at your master dark and flat (and bias, if you use one).
2. In **Tools → Settings → Plate Solvers**, find ASTAP and/or StarFix (Auto-detect). On the **Plate Solve** tab, choose the primary solver (and a fallback, if you have both) and check that the status lines show ✓.
3. On the **Run** tab, click **Start Monitoring**, or set **Schedule Start** and **Schedule Stop** and leave it. For a night with several targets, choose **Batch** on the Run tab and add a row for each target's folder (Section 6).

Each frame is calibrated into `Output Directory\Calibrated\<frame>_CAL.fits` (or `Calibrated\<filter>\<frame>_CAL.fits` with a folder for each filter ticked), and that file is then plate-solved in place, so its header carries the WCS solution. With Calibration off, the original frame is plate-solved in place instead.

For frames you already have, use **Process Existing Files** on the Run tab: one pass over the folder, then it stops.

New to calibration masters? **Section 2, Calibration Walkthrough**, takes you through making a full set and using it, step by step.

To read or print this guide outside the app, use **Help → Save User Guide as PDF**.

## 2. Calibration Walkthrough

This section takes you through making a full set of calibration masters and using them, one step at a time, the way the AAVSO guide recommends [8]. The reference sections that follow explain each control in detail; you don't need them to follow these steps.

The example camera below is a ZWO ASI183MM at gain 0, offset 4, 1×1 binning and −10 °C, with L, R, SG, SI, SR and V filters. **These are only examples: use your own camera's settings.**

### What you will make

| Master | How many | Used for |
| --- | --- | --- |
| Bias | one | dark scaling |
| Long dark | one, at least as long as your longest light (for example 360 s) | every light, scaled to its exposure |
| Dark-flats | one per flat exposure | correcting the flats, once |
| Flats | one per filter, corrected with its dark-flat | every light of that filter |

When it's done, the Data tab uses three files:

| Data tab box | File |
| --- | --- |
| Darks | the long master dark |
| Bias | the master bias |
| Flats | the corrected master flat for the lights' filter |

### Step 1. Take the frames

Take them all with the same gain, offset, binning and temperature as your lights.

- **Bias**: about 100 frames, at the shortest exposure the camera allows (in NINA, the Bias frame type).
- **Dark-flats**: about 20 frames for each flat exposure, each at exactly that flat's exposure. Look up the flats' exposures in their file names or headers (for example L 0.94 s, R 2.96 s, V 1.50 s).
- **Long dark**: about 15 frames, at least as long as your longest light (for example 360 s).

### Step 2. Sort and unzip

- Put each group in its own folder: the bias frames in one, the long darks in another, and the dark-flats in **one folder per exposure**.
- FITS Calibrator can't read `.zip` files. If your frames are zipped, unzip them into a folder first.

### Step 3. Check that Combine is Mean

On the **Master Frames** tab, **Combine** should be **Mean** (the default). Use it for every master in this walkthrough.

Why: many cameras save their data in coarse steps (a 12-bit camera saved as 16 bits uses steps of 16 ADU). With low-noise frames such as bias frames, the median snaps to one of those steps. In one test the median bias was 272 ADU while the true level, which the mean keeps, was 274.2 ADU. Sigma clipping has already removed satellites and cosmic rays, so the median gains nothing. (More in Section 7.)

### Step 4. Build the master bias

On the **Master Frames** tab:

1. **Source Frames**: the bias folder.
2. **Output Directory**: where you keep your masters.
3. **Frame type**: Bias. **Combine**: Mean.
4. Click **Build Master**.

![Master Frames tab set up to build a master bias with Combine: Mean](Docs/images/masters_bias.png)

After each build, the Log shows a short **quality summary** of the new master (its level, noise, hot pixels and the level in the centre and corners) and warns about anything odd. See *Quality summary* in Section 7.

### Step 5. Build the master dark-flats

Still on the Master Frames tab, for **each** dark-flat exposure folder:

1. **Source Frames**: that exposure's folder.
2. **Frame type**: Dark flats. **Combine**: Mean.
3. Click **Build Master**.

Use the same Output Directory each time, so all the dark-flats end up together.

### Step 6. Correct the master flats

Each flat now has its dark-flat subtracted. There are two ways, depending on what you have.

**From raw flats:** Source Frames = the raw flats of one filter, Frame type = Flats, under **Subtract from each flat before combining** choose **Dark flats**, click **Master File** and pick the dark-flat with the same exposure, then **Build Master**.

**Fixing a master flat you already have:** put that master flat **alone** in a folder and use that folder as Source Frames. Then do the same as above: Frame type = Flats, Dark flats, **Master File** = the matching dark-flat, **Build Master**.

> **Watch out:** the corrected flat gets the **same file name** as the original. Always choose a different Output Directory (for example a new folder called "Corrected Flats"), or the original is overwritten.

Repeat for each filter. To check that it worked, the corrected flat's header has a `DFLATSUB` line.

![Master Frames tab correcting a master flat with its dark-flat](Docs/images/masters_flat_darkflats.png)

**Several filters at once:** put each filter's raw flats in its own subfolder (for example `Flats\B`, `Flats\V`, `Flats\R`), choose the parent folder as Source Frames and tick **Build one master from each subfolder**. With **Master bias + master dark scaled** as the subtraction, one build corrects flats of every exposure.

### Step 7. Build the long master dark

On the Master Frames tab: Source Frames = the long darks folder, Frame type = **Darks**, Combine = **Mean**, then **Build Master**.

### Step 8. Check that your darks scale well (once per camera)

This is optional, but it tells you whether dark scaling suits your camera. You need a second, shorter master dark (built the same way, with Mean).

1. Open **Tools → Test Dark Scaling**.
2. Choose the master bias, the long master dark and the shorter master dark.
3. Click **Run Test**, and look at the **Scaled error** column.

**Well under 1 ADU everywhere** means scaling works. A small offset (under about 1 ADU) only in the corners is harmless: sky subtraction in your photometry removes it.

![Test Dark Scaling: a 240 s dark scaled to 180 s, largest scaled error 0.34 ADU](Docs/images/test_dark_scaling.png)

### Step 9. Calibrate your lights

**The easy way: the wizard.** On the **Data** tab, set the **Input Directory** to your lights, then click **Set Up Scaled Darks** (beside the Calibration heading). It takes you through four pages:

1. **Master bias** — choose it. It must be a real bias (zero-second or shortest exposure); a dark chosen by mistake is refused.
2. **Long master dark** — choose it. It is checked against the bias (same gain, offset, binning, temperature and size) and against the lights in the Input Directory: a dark shorter than your longest light is refused, because darks are only scaled down.
3. **Flats** — one corrected master flat, a flat library folder, or no flats. A flat that hasn't been corrected with a dark-flat, or a library with no flat for one of your lights' filters, is pointed out.
4. **Check and finish** — shows exactly what will be set, lists anything still to look at, and offers **Test Dark Scaling** (Step 8) with your bias and dark filled in.

Each file is checked as soon as you choose it: ✓ means fine, ⚠ means look at it (you can continue), ✗ means it can't be used (Next stays greyed out until you choose another). **Finish** sets the Data tab exactly as in the list below; **Cancel** changes nothing. The wizard doesn't build masters: if one is missing, build it on the Master Frames tab first (Steps 4 to 7).

![Set Up Scaled Darks, step 2: the long master dark checked against the bias and the lights](Docs/images/wizard_dark.png)

**By hand**, on the **Data** tab:

1. **Input Directory**: the folder of light frames. **Output Directory**: where the `Calibrated` folder should go.
2. Switch **Calibration** on and choose **Master files**.
3. **Darks**: tick it and choose the long master dark. Leave "use a dark library folder" unticked.
4. Tick **Scale the dark to each light's exposure**.
5. **Bias**: tick it and choose the master bias.
6. **Flats**: tick it and choose the corrected master flat for the lights' filter. Or tick **Flats: use a flat library folder** and choose the folder of corrected master flats: each light then gets the flat for its own filter.
7. **Dark flats**: leave it **unticked**, because the flats are already corrected.

![Data tab set up for scaled darks: long dark, Scale ticked, master bias, corrected V flat, Dark flats unticked](Docs/images/data_tab.png)

Under each box, a line describes the master it points at (exposure, filter, gain, temperature, how it was combined), or says ✗ when the file is missing or wrong. Check these lines before a run.

Then, on the **Run** tab, click **Check Masters** to compare the masters with the lights without calibrating anything. When it says they match, click **Process Existing Files** (or Start Monitoring).

With one master flat, do one filter per run. With the flat library, a whole night of several filters is done in one run.

What you should see:

- The masters are checked against the lights before anything is calibrated. If something doesn't match, you're told what (see Header check in Section 4).
- For each light, the Activity Log shows the dark it used and the scale, for example `scaled ×0.5` for a 180 s light with a 360 s dark.
- Each calibrated file's header records the dark (`DARKFILE`), the scale (`DARKSCAL`) and the bias (`BIASFILE`); with the flat library, also the flat (`FLATFILE`).

![Run tab after Process Existing Files: frames calibrated with a scaled dark and plate-solved](Docs/images/run_tab.png)

### Step 10. Keep it tidy

- Keep the masters you're using in one folder (for example `Calibration Frames\Current`), so it's obvious which ones they are.
- Once the masters are built and checked, you can delete:
  - the raw frames they were built from (or zip them, if you might want to rebuild);
  - the dark-flats, once the flats are corrected;
  - the original uncorrected master flats.
- **After moving or renaming a master, point the Data tab boxes at its new place.** The line under the box shows "✗ File not found" until you do; a run would stop with "✗ Missing calibration master".
- Make new masters when you change the camera, gain, offset, binning or temperature, or when the optics change (for flats). Many observers also remake them every few months.

### If something goes wrong

- **"✗ Missing calibration master"**: a master was moved, renamed or deleted. Point its Data tab box at the file again.
- **"Master dark exposure … is shorter than the lights"**: darks are only scaled down. Use a dark at least as long as your longest light.
- **"… is not a bias frame"**: the Bias box holds a short dark, not a real bias. Choose the master bias.
- **"Master flat … is already dark-calibrated (DFLATSUB …)"**: untick Dark flats on the Data tab. The flat is already corrected.
- **"… has no dark-flat subtracted"**: the flat hasn't been corrected yet. Do Step 6, or tick Dark flats with the matching dark-flat.
- **A "masters don't match" window**: it lists what differs. Press **Cancel** and pick the right master, unless you're sure the difference doesn't matter.
- **Not sure a master is right?** Open it on the **QC** tab (Section 8). It shows the master's header, levels, a preview and any problems, and can compare it with another master.

## 3. Layout and Menus

The window has five tabs:

- **Data** — the Input and Output Directories, and the calibration masters.
- **Plate Solve** — which plate solver is used first, which is tried if it fails, and the search settings.
- **Run** — Monitor, Process Existing Files, the status counters, Errors & Warnings and the Activity Log.
- **Master Frames** — combine a folder of raw darks, flats or bias frames into a saved master.
- **QC** — Quality Check: choose any master and see whether it is fit to use, or compare two masters.

The menus:

- **File → Import 2.x Settings** — copies your folders, masters, ASTAP path, search radius, schedule and Master Frames choices from a FITS Calibrator 2.x settings file (`fits_calibrator_settings.json`, kept beside the 2.x program).
- **File → Exit** — closes FITS Calibrator.
- **Tools → Settings → Plate Solvers** — where ASTAP and StarFix are installed.
- **Tools → Settings → General** — whether to check for updates at startup, and where FITS Calibrator keeps its files.
- **Tools → Test Dark Scaling** — checks whether your camera's darks scale well (Section 9).
- **Tools → Diagnostics** — the session log (see section 9).
- **Help** — Quick Start, this User Guide, Save User Guide as PDF, Revision History, Check for Updates, Previous Versions, Support, Submit Feedback and About.

**Help on screen.** Hover over a button, box or option to see what it does. A small **[?]** beside a section heading opens a short explanation of that section: Directories, Calibration, Dark and flat libraries and dark scaling, Plate Solve, Monitor, Process Existing Files, Build a Master Frame, Combine (Median or Mean, on the Master Frames tab and for Raw frame folders), the flats' subtraction box, Quality Check, and Test Dark Scaling.

![The [?] beside Calibration on the Data tab](Docs/images/help_calibration.png)

Every choice you make is saved when you start a run, when you close the window, and when a run stops. If you close the window while Monitor, Process Existing Files, a scheduled start or a master build is running, you are asked first, because closing stops it. Folders, masters and plate-solve choices cannot be changed while Monitor or Process Existing Files is running; stop it first.

## 4. Data Tab

### Directories

**Input Directory** — the folder that holds the light frames, or that your capture program saves new ones to. Subfolders are included (NINA, for example, saves each night and filter in its own subfolder). Files with the extensions `.fits`, `.fit` and `.fts` are processed, and so are tile-compressed `.fz` files (`.fits.fz`), for example from NINA with FITS compression turned on (see Compressed FITS below).

**Output Directory** — where the `Calibrated` folder is created. It follows the Input Directory until you choose a different folder. Input and Output can be the same folder: anything inside `Calibrated` is never processed again.

**Put calibrated lights in a folder for each filter** — tick it to sort the calibrated lights by the `FILTER` value in each light's header: `Calibrated\V\`, `Calibrated\R\`, `Calibrated\SR\` and so on, with the filter name exactly as your camera software wrote it. A light with no `FILTER` goes into `Calibrated\No filter\`. It works with one flat or a flat library, and is only used when Calibration is on. Unticked (the default), every calibrated light goes into `Calibrated` itself.

### Compressed FITS (.fz)

FITS Calibrator reads and writes **tile-compressed FITS**, the standard compressed form of FITS made by CFITSIO and fpack, and by NINA when its FITS compression is turned on. The file is a normal FITS file whose image is stored in small compressed pieces (one image row each), usually named `.fits.fz`. Astropy and other software built on CFITSIO open it directly, and so does VariLab 2.0.

**Reading.** Lights, darks, flats, bias frames and masters can all be `.fz` files, on the Data tab, the Master Frames tab, the QC tab and in a Batch; the folder watcher picks up new `.fz` frames as well. Three compression types are read:

| Type | What it is | NINA's name |
|---|---|---|
| `RICE_1` | Rice coding. **NASA-preferred: HEASARC's recommended standard (fpack default)**, used by professional archives. | RICE |
| `GZIP_1` | gzip of each piece. | GZIP1 |
| `GZIP_2` | gzip after "shuffling" the bytes so that the high bytes sit together. Compresses camera frames best: a raw ASI183 frame becomes 5.4× smaller, losslessly. | GZIP2 |

Both integer frames (straight from the camera) and floating-point frames (calibrated or masters, stored with rounding and dither) are read. The pixels are exactly the ones astropy reads from the same file. `HCOMPRESS_1` and `PLIO_1` are **not supported**: such a file is reported with a clear message and skipped. (HCOMPRESS was made for the Digitized Sky Survey and is rarely used today; PLIO is a format for pixel masks and can't hold a camera frame at all.)

A compressed raw frame can't be plate-solved in place (Calibration off), because solving writes into its header. If the Input Directory (or a Batch input folder) already holds .fz frames, Start refuses with a message naming one of them; a .fz that arrives later is skipped and the log says why. With Calibration on, the calibrated copy is solved as usual.

**Writing compressed calibrated lights.** Below the Directories, **Compress calibrated lights** chooses how each calibrated light is saved:

![Compress calibrated lights set to RICE_1, rounding level 16, SUBTRACTIVE_DITHER_2](Docs/images/compress_output.png)

- **None** (the default): `<frame>_CAL.fits`, as before.
- **RICE_1** (recommended): `<frame>_CAL.fits.fz`, about 4.7× smaller, and the fastest to open (about 2.4× faster than GZIP_2).
- **GZIP_2**: about 6 % smaller than RICE_1, slower to open.
- **GZIP_1**: larger. Not recommended.

A calibrated frame is floating point, and its lowest bits hold nothing but noise, so it hardly compresses without rounding: a lossless copy is only about 1.2× smaller. So each pixel is rounded to a step of the background noise divided by the **Rounding level** (16 by default). With 16, the step is 1/16 of the noise, and rounding adds about 0.02 % to the total noise, far below anything photometry can see. The noise is measured separately for every image row, as fpack does. A higher level rounds less and makes larger files; fpack's own default is 4.

**Dither** makes the rounding unbiased: a known random offset is added before rounding and taken away when the file is read. **SUBTRACTIVE_DITHER_2** (the default) also keeps pixels that are exactly 0 exactly 0. SUBTRACTIVE_DITHER_1 dithers every pixel. NO_DITHER rounds without dither (not recommended).

With GZIP_1 or GZIP_2 you can tick **Lossless (no rounding)** to keep every pixel exactly (about 1.2× smaller). RICE_1 can't store floating-point pixels without rounding.

**Safety.** The calibrated frame is written uncompressed first and plate-solved, then compressed to `<frame>_CAL.fits.fz`. The compressed file is read back and checked pixel by pixel: every pixel within half a rounding step (exactly equal when lossless), every NaN still NaN, and every 0 still 0 with SUBTRACTIVE_DITHER_2. A rounded file can't hold an infinite value, which a calibrated light has wherever the master flat is 0 (a dead pixel): such pixels are saved as blank (NaN), and the log says how many. Lossless GZIP keeps them as they are. Only then is the uncompressed `_CAL.fits` deleted. If anything fails, the uncompressed file stays and the log says why. The log line for each frame gives the type, the sizes before and after, and how much smaller the file is. Masters are always saved uncompressed.

**Two frames with the same name.** `light.fits` and `light.fits.fz` (or `light.fz`, or two frames with the same name in different subfolders, or in two Batch rows that share an output folder) would both be saved as `light_CAL`. In one run the first is calibrated and the second is not, with a log line naming both. The second is not plate-solved either, so its raw file is left unchanged. Rename or move one of them.

**Before archiving with rounding:** check it once on your own data. Calibrate one night both ways, run the same photometry (VariLab, for example) on the plain and the compressed frames, and compare the magnitudes star by star: the differences should be far below the magnitude errors.

### Calibration

Switch **Calibration** on, then choose what you point it at:

- **Master files** — each box holds a finished master FITS file, used as it is.
- **Raw frame folders** — each box holds a folder of raw calibration frames of one kind. FITS Calibrator combines each folder into a master when you start (5σ clipping, then the median or the mean; see Appendix A) and keeps it in memory for the run. Nothing is saved; use the Master Frames tab to save a master.

With Raw frame folders, **Combine** chooses how: **Mean** (the default) or **Median** (what version 2.x always did). It works like Combine on the Master Frames tab (see *Why Mean is the default*, Section 7), so a master built at the start of a run matches one built there with the same choice. The run log says which was used, and the quality summary after each master warns if a median master is stuck on coarse steps.

Tick **Darks**, **Flats**, **Dark flats** and **Bias** for the corrections you want and fill in their boxes. Each box remembers a folder and a file separately, so switching between Master files and Raw frame folders keeps both.

The corrections are applied in this order, and an unticked one is skipped:

1. **Bias** — the master bias is subtracted.
2. **Dark** — the master dark is subtracted as it is (unless dark scaling is on, below), so use darks taken at the same exposure, gain, offset, binning and temperature as the lights.
3. **Flat** — the frame is divided by the master flat after the flat has been divided by its own mean, so the light keeps its brightness level.

A dark that was not bias-subtracted still contains the bias. If you tick both Bias and Darks with such a dark, the bias is removed twice. With darks that match the lights' exposure, tick Darks only.

**The line under each box.** Under each ticked box, a line describes what it points at, read from the header:

- a master file: its exposure, filter (flats), gain, offset, binning, temperature, how it was combined (for example `mean of 15`) and, for a flat, whether a dark-flat was subtracted;
- a library or raw-frames folder: how many masters or frames it holds, with their filters or exposures;
- **✗** when the file or folder is missing, is a folder where a file is expected (or the reverse), or is not a FITS image; **✗ Not a bias frame** when dark scaling is on and the Bias box holds something else;
- **⚠** for a flat with no dark-flat record while Dark flats is unticked, or an already-corrected flat while Dark flats is ticked.

The lines are refreshed when a box changes and whenever you come back to the window, so a master moved or deleted outside the app shows up at once.

### Dark flats

A flat contains dark current and bias as well as the light it recorded. The AAVSO method subtracts a **dark-flat** from each flat before the flat is used: a dark taken with the same exposure, gain, offset, binning and temperature as the flats [8].

- With **Master files**, choose a master dark-flat. It is subtracted from the master flat when the run starts. (Subtracting it from the finished master gives the same result as subtracting it from each raw flat, because the median moves with it.)
- With **Raw frame folders**, choose a folder of raw dark-flats. They are combined into a master dark-flat, which is subtracted from each raw flat before the flats are combined.

The dark-flat must match the flats: the same exposure (within 1%), gain, offset, binning, readout mode and temperature (within 10%). If it does not, or a value cannot be checked because a keyword is missing, **nothing is processed** and the Errors & Warnings panel says what differs.

A master flat built on the Master Frames tab with dark flats subtracted carries a `DFLATSUB` keyword. For such a flat, leave Dark flats unticked: if it is ticked, the run stops rather than subtract twice. A master flat with no `DFLATSUB` keyword (made by an earlier version, or by other software) gets a warning in the log, but the run goes on. If other software already dark-calibrated it, ignore the warning.

### Dark library

With **Master files**, tick **Darks: use a dark library folder** and point Darks at a folder of master darks (for example one folder per camera setup). Each light then gets the master dark with the same exposure (within 1%), gain, offset, binning, readout mode, temperature (within 10%) and size. The Activity Log names the dark used for each exposure, and the calibrated file records it in its `DARKFILE` keyword. If no dark in the library matches a light, that light is not calibrated and the log says what was missing. With dark scaling on, the shortest library dark at least as long as the light is scaled down to it.

The library is read once at the start (only the headers) and at most two darks are kept in memory at a time.

### Flat library

With **Master files**, tick **Flats: use a flat library folder** and point Flats at a folder of master flats, one per filter (for example `Calibration Frames\Current\Master Flats`). Each light gets the master flat with its filter (case and spaces ignored), gain, offset, binning, readout mode, temperature (within 10%) and size, so a night of several filters is calibrated in one run. If two flats match, one with a dark-flat record (`DFLATSUB`) is used first, then the one with the newest `DATE-OBS`. The Activity Log names the flat used, and the calibrated file records it in its `FLATFILE` keyword. A light with no `FILTER` keyword, or with no matching flat, is not calibrated and the log says why.

- **Flats already corrected** with dark-flats (built on the Master Frames tab): leave **Dark flats** unticked. If it is ticked, those lights are refused rather than corrected twice.
- **Flats not corrected yet**: tick **Dark flats** and point it at a folder of master dark-flats (one per flat exposure) or a single master dark-flat. Each flat gets the dark-flat of its own exposure. Browse picks a folder; type or paste a file path for a single dark-flat.

Only the headers are read at the start; at most two flats are kept in memory at a time.

### Dark scaling

Tick **Scale the dark to each light's exposure** to use AAVSO's scaled-dark technique [8]: the dark current is scaled down from a longer dark to the light's exposure, using a real master bias.

```
scaled dark = bias + (dark − bias) × (t_light − t_bias) / (t_dark − t_bias)
calibrated  = (light − scaled dark) ÷ normalised flat
```

- It needs **Bias** ticked with a real master bias: one whose `IMAGETYP` says Bias, or a zero-second (at most 0.01 s) exposure. A short master dark (for example 1 s) is refused, because its own dark current would be scaled too.
- Darks are only scaled **down**. The dark must be at least as long as the light. Scaling up multiplies the dark's noise and any amplifier glow, so it is refused.
- With scaling on, every light uses a scaled dark: one method per run. The bias is part of the scaled dark, so it is not subtracted a second time.
- The calibrated file records the dark (`DARKFILE`), its exposure (`DARKEXP`), the scale (`DARKSCAL`) and the bias (`BIASFILE`).

Before you rely on it, check that your camera's darks scale well with **Tools → Test Dark Scaling** (Section 9).

**Set Up Scaled Darks.** The button beside the Calibration heading opens a wizard that checks your master bias, long master dark and flats, one page at a time, and then sets the boxes for scaled darks: Master files; Darks, Scale and Bias ticked; the dark library and Dark flats unticked. See Section 2, Step 9.

### Header check

Before any light is calibrated, the masters' headers are compared with the lights' headers:

- **Master dark**: the same gain, offset, binning, readout mode, temperature (within 10%) and size; and, without scaling, the same exposure (within 1%).
- **Master flat**: the same filter (case and spaces ignored), gain, offset, binning, readout mode, temperature and size. With the flat library, the check is that every filter among the lights has a matching flat; the log names the flat each filter gets.
- **Master bias**: the same gain, offset, binning, readout mode, temperature and size.
- **Raw frame folders**: the frames in each folder must agree with each other (and darks and dark-flats in exposure, flats in filter).

A value that one header has and the other lacks is reported as "can't verify". Lights of more than one setup (several filters or exposures) are checked one setup at a time.

- **Process Existing Files** lists every problem and asks. **Cancel** (the default) stops with nothing processed; **Proceed anyway** calibrates with the masters as they are. The choice and the list are written to the log.
- **Monitor** and a scheduled start cannot ask, so a problem stops the run and is logged in the Errors & Warnings panel. The check is run on the frames already in the folder, and again on the first frame of each new setup that arrives (a new filter or exposure).

![The header check: a 240 s dark and an R flat chosen for V lights of 180 s](Docs/images/mismatch_dialog.png)

**Missing masters stop the run.** If any ticked master file is missing or cannot be read, or a raw-frames folder is missing or empty, nothing is processed: the Errors & Warnings panel names the file, the status shows "✗ Missing calibration master", and Monitor stops watching. Untick that frame type or fix its box, then start again.

A frame that is not the same size as a master (for example a different binning) is not calibrated: the error says which master and both sizes.

## 5. Plate Solve Tab

Switch **Plate Solve** on, then choose the solvers:

- **Primary solver** — **ASTAP** or **StarFix**, tried first on every frame.
- **Fallback solver** — **None**, or the other solver, tried on a frame only when the primary fails on it. Choosing the primary's solver here swaps the two.

![Plate Solve tab: StarFix first, ASTAP as the fallback, with the blind search](Docs/images/platesolve_tab.png)

FITS Calibrator can use two plate solvers, each a separate program you install yourself; where each is installed is set in **Tools → Settings → Plate Solvers** (section 9):

- **ASTAP** (Han Kleijn) — needs one of its star catalogs (D05, D20, D50, D80, H17, H18, …) installed beside it. It can also search the whole sky (the blind search below).
- **StarFix** (ArtTrail/StarFix) — solves against its own offline Gaia DR3 catalog, which you download once from inside StarFix (Tools → Download Gaia Catalog). FITS Calibrator runs StarFix's built-in solver directly; StarFix does not need to be open. StarFix only searches around the header's RA/DEC.

Using both covers more frames: when one solver fails on a frame (too few stars matched, an unusual field), the other often succeeds. Under the choices, a status line for each solver in use shows whether it was found and whether its catalog is installed; ✓ means ready.

The solver writes the solution into the file it solves: the `_CAL.fits` file when Calibration is on, otherwise the original frame. No copy is made. Check the `PLTSOLVD` keyword, or the Platesolved counter, to see which frames solved; the Activity Log says which solver solved each one. On a successful solve, the header's `RA` and `DEC` are also set to the solved field centre; the solvers only add the WCS keywords, so a wrong mount-reported position would otherwise stay in the header.

**Search radius** — how far, in degrees, from the RA/DEC in the frame's header the solvers look. A smaller radius solves faster when the pointing is good. The default is 0.5°.

**Finally, retry with an ASTAP blind search** (default on; shown when ASTAP is one of the solvers) — if the header's RA/DEC is wrong, for example after a mount sync or pointing error, the true field is outside both solvers' normal search and every frame fails, however good the image. The blind search (radius 180°, automatic field of view) recovers from that, at the cost of roughly 1–2 extra minutes for each frame that reaches it.

**Order of attempts** on each frame, stopping at the first that succeeds:

1. the primary solver;
2. the fallback solver, if one is chosen;
3. the ASTAP blind search, if ticked.

The blind search comes last because it is slow and only needed when the header position is wrong. Frames that solve on the first attempt are not affected by the others. Each attempt is given up to 5 minutes.

## 6. Run Tab

### Folders: Data tab folders or a Batch

**Folders** at the top of the tab chooses which folders a run uses:

- **Data tab folders** — the Input and Output Directory on the Data tab: one folder of lights, one `Calibrated` folder.
- **Batch (several folders)** — a list of folders, for a night with several targets. Each row is one target:
  - the tick box: ticked rows are part of the run; untick a row to leave it out tonight without deleting it;
  - **Name** — used only in the log, where every line from that folder starts with `[Name]`. Left blank, the target's name is taken from the folder: `W:\NINA Acquisitions\NGC 7790\2026-12-11\LIGHT` gives `NGC 7790` (shown greyed in the box);
  - the folder of lights (subfolders included), and where its `Calibrated` folder goes. The output follows the input until you choose a different folder;
  - **▲ ▼** move the row (Process Existing Files goes from the top), **Remove** deletes it. **Add Row** adds one.

![Run tab with a Batch of four targets](Docs/images/run_batch.png)

Everything else comes from the Data and Plate Solve tabs and is used for every row: the masters, dark scaling, the flat library, a folder for each filter, and plate solving. The masters are loaded once. With **scaled darks** and a **flat library**, each target's exposures and filters are matched frame by frame, so one setup covers the whole night.

With a Batch:

- **Start Monitoring** watches every ticked row at once and processes each frame as it lands, one frame at a time. A folder that doesn't exist yet is waited for (it is looked for every 15 seconds), so you can start before NINA creates it; its row shows ⏳ until then. **Schedule Start** and **Schedule Stop** apply to the whole Batch.
- Each folder's lights are checked against the masters when its first frames arrive. If they don't match (a filter with no flat, say), **that folder alone stops**: its row turns red and the problem is in Errors & Warnings. The other rows carry on.
- **Process Existing Files** goes through the ticked rows one after another. A folder that doesn't exist is skipped. If a folder's lights don't match the masters, the window names the folder, and **Cancel** skips only that folder.
- **Check Masters** checks every row's lights against the masters.
- Each row shows what it is doing and how many frames it has calibrated and solved; the counters under the buttons are the totals of all rows.
- The rows are saved, so the next night you only change what's different (the date folder, for one).

While the Batch is chosen, the Data tab says so above its Input and Output Directory, which a run then doesn't use.

### Monitor

**Start Monitoring** first loads or builds the masters, then processes every frame already in the Input Directory, then watches the folder and processes each new frame as it arrives. A new file is processed once its size has stayed the same for three checks 3 seconds apart, so a frame still being written is not read early; a file whose size is still changing after 2 minutes is skipped with a warning. Frames are processed one at a time, in the order they become ready. **Stop** stops watching; a frame already being calibrated or solved finishes first.

**Schedule Start** (HH:MM, 24-hour clock) — Start Monitoring then waits until that time, counting down in the status line. If the time has already passed today, you are asked whether to start now or at that time tomorrow. Stop cancels a scheduled start.

**Schedule Stop** (HH:MM) — monitoring stops at that time. You can change it while monitoring; the countdown under the buttons shows when it will stop.

### Process Existing Files

**Start** makes one pass over every frame already in the Input Directory (subfolders included, the `Calibrated` folder excluded), then stops. **Cancel** stops after the frame in progress. At least one of Calibration and Plate Solve must be on.

**Check Masters** runs the header check on its own: it loads (or, with Raw frame folders, builds) the masters and compares them with every light in the Input Directory. Nothing is calibrated or written. The notes (which dark and flat each setup gets) are in the Activity Log, any problems in Errors & Warnings, and the status line gives the result: **✓ Masters match the lights**, or the number of problems. Use it before a long run, after changing masters, or to check a new night's lights.

Before either kind of run starts, the settings are checked, and anything missing is listed: the Input Directory must exist, the Output Directory must be set (with a Batch: at least one row ticked, each ticked row with an input and an output folder), each chosen plate solver must be found when Plate Solve is on, at least one master must be set when Calibration is on, dark scaling needs a dark and a master bias, Dark flats (when ticked) needs a dark-flat file or folder, at least one of Calibration and Plate Solve must be on, and the Schedule Stop time must be a valid time.

### Calibration frames among the lights

The Input Directory may also hold bias, dark or flat frames, for example in a `darks` subfolder. They are not lights, so a run skips them. A frame is skipped when:

- its `IMAGETYP` says bias, dark, flat or dark-flat; or
- its `IMAGETYP` says light, or is missing, but its file name says bias, dark, flat or dark-flat (some capture programs write `LIGHT` into every frame), unless it is in a `LIGHT` folder and its `IMAGETYP` says light; or
- the same, but a folder between the Input Directory and the file says so. The folder nearest the file counts first, and a `LIGHT` folder settles it: `Dark Nebula\2026-12-30\LIGHT\R` holds lights.

Only whole words count (`darks_60s`, `MasterDark` and `FlatWizard` do, `Tobias` doesn't). The skipped files are named in Errors & Warnings with the reason, and counted in the status line and in the summary at the end of the run. If a light is skipped by mistake, rename the file or folder. Check Masters leaves out the same frames.

### Orbit sessions (NINA)

**Orbit** is the link between ArtTrail apps. With it, another app, on this computer or another one, can ask FITS Calibrator to watch a folder. The **Live Calibration** plugin for NINA does this: its Start instruction opens a session at the beginning of a target, and its End instruction ends it. Each target can have its own session, so you don't set up a Batch beforehand.

To allow it, tick **Tools → Settings → Orbit → Allow Orbit connections**. It is off by default.

**If NINA runs on another computer**, pair the two once:

1. In FITS Calibrator, open **Tools → Settings → Orbit**. Tick **Allow Orbit connections** and **Allow Orbit connections from other computers**, then press **Pair a Computer**. It saves these settings and shows a code. If Windows asks whether FITS Calibrator may use the network, allow private networks.
2. In NINA, open **Plugins → Live Calibration**. Press **Find** (or type this computer's name or IP address), type the code and press **Pair**. A code works once and for 5 minutes.
3. Still in NINA, fill in **Folders on both computers**: the folder NINA saves to, and the same folder as the FITS Calibrator computer opens it, for example `D:\NINA Acquisitions` and `W:\NINA Acquisitions`. FITS Calibrator must be able to open it, so it has to be shared on the network.
4. Press **Test connection**.

In NINA, the Output folder is then a folder as the FITS Calibrator computer sees it. FITS Calibrator can't be started from another computer: leave it open. The connection is encrypted, only paired computers are answered, and only on your local network. Either computer can end the pairing with **Unpair**. Unpairing, or turning off connections from other computers, also ends the sessions that computer opened, once the frames they have are finished.

While there are sessions, the Run tab lists them under **Orbit sessions**, with their folders and counts:

![Run tab with two Orbit sessions](Docs/images/run_orbit.png)

- A session uses the masters, plate solving, compression and filter-folder settings that the Data and Plate Solve tabs have when it opens. Changing them later affects the next session, not an open one.
- **Only frames that arrive after the session opened are calibrated.** The watched folder is usually the target's top folder, which also holds earlier nights; those are left alone. Use Process Existing Files for frames that were already there.
- Subfolders are watched too, so NINA's new date folder at 0h UTC and its filter folders are found. A folder that doesn't exist yet is waited for.
- The settings are checked first, as for Start. If something is wrong (a missing master, a folder that can't be reached), the session is refused and the reason is shown in NINA.
- If the lights don't match the masters, that session stops, with the problem in Errors & Warnings. The others carry on.
- When a session is ended, the frames it has are finished first, and it keeps looking for one more minute in case the last frame is still being saved. The log then gives the totals.
- A session ends when NINA runs the End instruction. If that never happens, for example because the sequence was stopped, press **End** beside the session. If you'd rather have forgotten sessions end by themselves, tick **Also end a session after this many minutes with no new frames** in Settings → Orbit. They then also end at **Schedule Stop** if that is ticked, and after 12 hours if no frame ever came.
- If a frame's file goes away before its turn, because the network connection dropped or its folder was renamed, it is processed when it is found again. A session that has been ended waits up to 5 minutes for such frames. Frames that don't come back are counted as failed and named in Errors & Warnings.
- Some network folders can't report new files. The log says so, and the session looks through the folder every 60 seconds instead.
- Starting a target again whose session is still open carries on with that session. If the settings or the master files have changed since it opened, a new session takes over.
- Start Monitoring refuses a folder that a session is already watching, and a session is refused for a folder that Monitor is watching, so no frame is calibrated twice. For the same reason a session is refused for a folder that another open session is watching, or one inside it.

To end all sessions at once, untick Allow Orbit connections and Save.

### Status

The status line shows Idle, Watching, Processing or the scheduled-start countdown, with the elapsed time of the run. **Calibrated** and **Platesolved** count frames that succeeded out of the frames found so far, with the number that failed beside each. These are for Monitor and Process Existing Files; Orbit sessions show their own counts.

### Errors & Warnings and the Activity Log

**Errors & Warnings** shows only warning and error lines, so a problem is not lost among routine lines. **Activity Log** shows every line of the run. **Clear** empties that panel only; every line is also in the session log (section 9).

**Pop Out** (next to the Activity Log's Clear) opens the Activity Log in a window of its own, which you can resize or move to another screen. It shows the same lines, live; its Clear empties both. Closing it doesn't affect the run, and clicking Pop Out again brings it back.

## 7. Master Frames Tab

Combines a folder of raw calibration frames of one kind (darks, flats, dark flats or bias) into a single master and saves it. You do not need this to calibrate: with Raw frame folders chosen on the Data tab, the masters are built automatically when a run starts. Use it to make a master to reuse on later nights, or for other software.

1. **Source Frames** — the folder of raw darks, flats or bias frames (that folder only, not its subfolders). The line under it shows how many FITS files it holds.
   - **Build one master from each subfolder** — tick it to point Source Frames at a folder of subfolders, each holding raw frames of one setup (for example one per filter, or one per dark exposure). One master is built from each subfolder in turn, all saved in the Output Directory. Loose files in Source Frames itself are ignored. A subfolder that fails is skipped and named at the end; the others are still built. With flats of different exposures, use **Master bias + master dark scaled** as the subtraction: a single dark-flat matches only flats of its own exposure.
2. **Output Directory** — where the master is saved. It follows Source Frames until you choose another folder.
3. **Frame type** — Darks, Flats, Dark flats or Bias. It sets the file name (`master_darkflat_…` for dark flats).
4. **Sigma clip** — the outlier rejection threshold in standard deviations (default 3.0). Lower values reject more; 2.5–3.5 is typical.
5. **Combine** — **Mean** (the default) or **Median** of the values that survive sigma clipping. The clipping is the same either way. Version 2.x always used Median; choose it only to match masters made that way. See *Why Mean is the default* below.
6. **Build Master**. **Stop** cancels it. **Open Output Folder** opens the folder the master is saved in.

The **Log** panel at the bottom of the tab shows the build as it happens: the number of frames, any warnings, and where the master was saved. The same lines are in the session log.

**Quality summary.** After each master is saved (and after each master built from raw frame folders at the start of a run), the log shows:

- its size, number of frames, median, mean, clipped σ (noise), minimum and maximum;
- for bias, darks and dark-flats, the number of hot and cold pixels (more than 5σ from the median); a long dark normally has many hot pixels;
- the level in the centre, the four corners and the left and right edges (200 × 200-pixel boxes), which shows amplifier glow and gradients;
- for flats, the corners as a percentage of the centre (vignetting), the normalised range, and the number of saturated pixels (65000 ADU or more).

Then it warns about anything odd, or says **Quality: no problems found**. The warnings:

- **NaN pixels**, where every frame was rejected;
- **a median master that snaps to coarse steps** (quantised camera data; see *Why Mean is the default* below) — build it with Mean;
- **a flat with a low level** (median under 5000 ADU), **saturated pixels**, or **corners under 50% of the centre**;
- **2 to 4 frames** (a single frame is taken to be an existing master being corrected);
- **a bias or dark-flat whose level differs** from the other masters of the same kind and setup in the Output Directory (a wrong offset or the wrong frames).

**Flats: Subtract from each flat before combining.** With Frame type Flats, this box appears. Choose what is subtracted from each raw flat before they are combined [8]:

- **Dark flats** (recommended) — a master dark-flat file (**Master File**), or a folder of raw dark-flats (**Raw Folder**), which are combined first. They must match the flats' exposure, gain, offset, binning and temperature.
- **Master bias + master dark scaled down to the flat exposure** — a real master bias and a master dark at least as long as the flats (see Dark scaling, Section 4).
- **Nothing** — the flats are combined as they are. This is not the AAVSO method, and a warning is logged.

If the frames to subtract don't match the flats, nothing is built and the log says why. What was subtracted is recorded in the master flat's header: `DFLATSUB` (and `DFLATEXP` for a dark-flat; `DFLATBIA`, `DFLATDRK` and `DFLATSCL` for a scaled dark). The Data tab reads `DFLATSUB` to know the flat is already dark-calibrated.

**Fixing a master flat you already made.** Put the master flat alone in a folder, choose that folder as Source Frames, pick Flats and Dark flats, and build. The result is the old master flat with the dark-flat subtracted, and it carries `DFLATSUB`.

The frames in the Source folder are checked against each other first (gain, offset, binning, temperature, and exposure for darks and dark flats, filter for flats). A mismatch is logged as a warning.

Each pixel of the master is the median (or mean) of the frames after one pass of sigma clipping (Appendix A).

**Why Mean is the default.** Many cameras write their data in coarse steps. A 12-bit camera saved as a 16-bit file, such as an ASI183 at gain 0, uses steps of 16 ADU. When the noise in each frame is smaller than a step (bias frames, dark-flats, short darks), the median of a stack snaps to one step for almost every pixel. It then throws away the real level, which lies between steps. In one test, 100 bias frames averaged 274.2 ADU: the median master was 272 everywhere, while the mean master was 274.1, with each pixel's own value kept. A mean keeps it. Mean loses nothing to Median on outliers either: satellite trails, cosmic rays and hot spots are removed by sigma clipping before the mean is taken. For flats, both work, because their noise is many steps wide. A mean master records `COMBINE = 'mean'`, `COMBSIG` and `NCOMBINE` in its header. The master is saved as a 32-bit floating-point FITS file with the first frame's header, named from that header:

```
master_<type>_<date>_<filter>_<temperature>_<exposure>_<gain>_<XxY binning>.fits
```

for example `master_flat_2026-11-21_R_-9.5_7.50_0_1x1.fits`. A part the header does not have is left out. The frames must all be the same size; a file that cannot be read is skipped with a warning.

All the frames must be of one kind and setup. A master dark should match the lights' exposure, gain, offset, binning and temperature; a master flat their filter, gain, offset and binning, with the optics unchanged since the flats were taken. Masters can be reused on later nights; make new ones when the camera or optical path changes.

## 8. QC Tab

The QC (Quality Check) tab looks at one master — a bias, dark, dark-flat or flat, made by FITS Calibrator or by other software — and tells you whether it is fit to use. The file is only read, never changed.

![The QC tab checking a corrected V flat, compared with the old uncorrected one](Docs/images/qc_tab.png)

1. **Master** — click **Browse** and choose the master FITS file. It is checked straight away. **Check** reads it again (after you rebuild it, or after typing a path).
2. **Check as** — the type is read from the header (`IMAGETYP`) or the file name. If that is wrong, choose Bias, Dark, Dark-flat or Flat: the type decides which checks apply. If your choice disagrees with the header, that is flagged.

What it shows:

- **Verdict** — **✓ No problems found**, or a **⚠** line for each thing to look at.
- **Statistics** — the same quality summary the log shows after a master is built (Section 7): size, number of frames, median, mean, clipped σ, minimum and maximum; NaN pixels; for bias, darks and dark-flats the hot and cold pixels (a long dark normally has many hot pixels); the level in the centre, corners and edges; and for flats the corners as a percentage of the centre (vignetting), the normalised range and any saturated pixels.
- **Header** — file, folder, type, `IMAGETYP`, size, exposure, filter, gain and offset, binning, set temperature, date, how it was combined (`COMBINE`, `NCOMBINE`) and what was subtracted or used (`DFLATSUB`, `DFLATEXP`, `BIASFILE`, `DARKFILE`, `DARKSCAL`, `FLATFILE`). "Mean of 1 frame" means an existing master that was re-processed, such as a flat corrected with a dark-flat.
- **Preview** — the master shrunk to fit and stretched so detail shows: vignetting and dust rings in a flat, amplifier glow in a dark.
- **Histogram** — the pixel values from 0.1% to 99.9%; the dotted line is the median. Regular gaps between the bars mean the camera writes its data in coarse steps (see *Why Mean is the default*, Section 7).

The warnings are those of the quality summary (NaN pixels, a median master stuck on coarse steps, a faint or saturated flat, corners under 50% of the centre, 2 to 4 frames, a bias or dark-flat level far from the other masters of the same setup in its folder), plus a flat with no dark-flat record (`DFLATSUB`) and a "bias" that is not a bias frame.

**How the verdict is decided.** QC is built into FITS Calibrator; it runs no outside program or script. It measures the master, then applies fixed rules. Every ⚠ comes from one of the rules below; if none applies, the verdict is **✓ No problems found**.

*What is measured:*

- **Median, mean, minimum, maximum** — from up to 1 million pixels spread evenly over the image (every pixel in a smaller image).
- **Clipped σ (the noise)** — 1.4826 × the median absolute deviation from the median; then the standard deviation of the pixels that lie within 3 × that value of the median. Stars, hot pixels and other outliers barely affect it.
- **Hot and cold pixels** — every pixel more than 5σ above or below the median. These are reported but never warned about, because a long dark normally has many.
- **Regions** — boxes of 200 × 200 pixels (smaller on a small image) at the centre, the four corners (50 pixels in from the edges) and the middle of the left and right edges. Each box's level is its mean after removing outliers (3σ clipping, repeated up to 5 times).
- **Vignetting (flats)** — the average of the four corner boxes divided by the centre box.

*The rules that give a ⚠:*

- **NaN pixels** (all) — any pixel is NaN (every frame was rejected there).
- **Coarse steps** (bias, darks, dark-flats combined with Median) — the values sit on a grid of steps of at least 0.5 ADU, and the step is 2 ADU or more, or at least half of σ.
- **Faint flat** (flats) — median below 5,000 ADU.
- **Saturated flat** (flats) — any pixel at 65,000 ADU or more.
- **Strong vignetting** (flats) — corners below 50% of the centre.
- **Few frames** (all) — 2 to 4 frames combined (`NCOMBINE`). 1 frame means a re-processed master and is not warned about.
- **Level unlike its neighbours** (bias, dark-flats) — other masters with FITS Calibrator's names (`master_bias_…`, `master_darkflat_…`) are in the same folder with the same gain, offset, binning and size (and, for dark-flats, exposure), and this master's median differs from their typical median by more than 5σ or 2%, whichever is larger.
- **No dark-flat record** (flats) — the header has no `DFLATSUB`.
- **Not a bias frame** (bias) — `IMAGETYP` does not say bias (or, with no `IMAGETYP`, the exposure is longer than 0.01 s).
- **Type disagrees** (all) — the type chosen in **Check as** is not the type in the header.

*Comparing two masters:*

- **Two flats** — each is divided by its own mean, then the second is subtracted from the first, giving a difference in %. **✓ agree to within 1%** needs both of these: the region levels of the difference are all within 1% of each other, and the clipped σ of the difference is under 1%. Otherwise it says they differ.
- **Anything else** — the difference is in ADU. If its median is under 1 ADU, the levels are called the same; otherwise it says which master is higher, and by how much.

These limits are rules of thumb, not hard limits: a ⚠ says *look at this*, not *throw it away*.

**Compare with another master (optional).** Click **Browse** beside **Second master** and choose a master of the same size. The tab shows this master minus the second one: the median, mean, clipped σ and range of the difference, the difference in the centre, corners and edges, and a difference image (grey = no difference, light = this master is higher, dark = lower). **Clear** removes the comparison.

- **Two flats** are compared after each is divided by its own mean, in % of the mean. Use it to see what changed between an old and a new flat of the same filter: dust that moved shows as rings, a gradient shows uneven panel light or a rotated camera. If they agree to within 1% everywhere measured, it says so.
- **Anything else** is compared in ADU. A dark against the master bias shows the dark current (and amplifier glow at an edge); a new bias against an old one shows whether the level has shifted.

**Why compare two masters?** The check above tells you whether one master looks healthy on its own. A comparison answers a different question: *is this master the same as that one, and if not, where and by how much?* Some common reasons:

- **Can I keep using my old flat?** Making flats takes time, so it is tempting to reuse them. Compare last month's flat with a new one of the same filter. If they agree to within 1%, the old flat is still good. If rings appear in the difference image, dust has moved or new dust has arrived, and the old flat will leave those rings (as dark or bright doughnuts) in your calibrated images. A smooth gradient across the difference means the light source was uneven or the camera was rotated or moved since the old flat was taken.
- **Did a change make a difference?** Compare a master before and after a change to see how big the effect really is. For example, the old flat against the same flat corrected with a dark-flat (Section 6): the difference shows how much the dark-flat removed. Small changes are normal, because a dark-flat is tiny next to a flat's level, but you can see it for yourself instead of guessing.
- **Do I need darks, or is the bias enough?** Compare a dark with the master bias. The median of the difference is the dark current for that exposure, in ADU. If it is only a few ADU everywhere, calibrating short exposures with the bias alone may be enough. If one edge is much higher, that is amplifier glow, which only a dark of the right exposure removes.
- **Has my camera changed?** Compare a new bias (or dark) with an old one of the same settings. If the level has shifted, the old masters no longer match your lights. A changed offset, a driver or firmware update, or a different set temperature can all cause this. Old masters that no longer match will make your calibrated images too bright or too dark, which changes your photometry.
- **Do two programs agree?** Compare a master made by FITS Calibrator with one made by other software from the same frames. They should agree closely; a large difference means one of them was built differently (for example, a different combine method, or frames that were left out).
- **Is one flat good for several nights?** Compare flats of the same filter from different nights. If they agree to within 1%, one flat can serve those nights; if they do not, use each night's own flat.

The difference image shows *where* two masters disagree: grey where they match, light where this master is higher, dark where it is lower. Rings, an edge or a smooth slope are easy to spot there, even when the numbers look small.

## 9. Settings, Diagnostics and Feedback

**Tools → Settings → Plate Solvers** — where each plate solver is installed:

- **ASTAP executable** — `astap.exe` on Windows. **Auto-detect** looks in ASTAP's usual install folders; **Download ASTAP** opens the ASTAP home page in your browser.
- **StarFix install folder** (on macOS, StarFix.app) — **Auto-detect** finds an installed StarFix; **Download StarFix** opens its latest release on GitHub.

Each shows whether the solver and its catalog were found. **Save** keeps the changes and updates the Plate Solve tab.

![Tools → Settings → Plate Solvers](Docs/images/platesolver_settings.png)

**Tools → Settings → General** — Check for updates at startup (and once a day while FITS Calibrator is open). Help → Check for Updates always works. The window also shows the folder where FITS Calibrator keeps its settings (`config.json`) and logs: `%AppData%\FITSCalibrator` on Windows. **Open Folder** opens it.

**Tools → Settings → Orbit** — **Allow Orbit connections** lets other ArtTrail apps, such as the Live Calibration plugin for NINA, open calibration sessions (Section 6). **Allow Orbit connections from other computers** does the same for computers you have paired; **Pair a Computer** shows the code for a new one, and **Unpair** removes one. **Also end a session after this many minutes with no new frames** is an optional safety net for sessions that are never ended. Make it longer than any pause you expect, such as waiting for clouds.

![Tools → Settings → Orbit](Docs/images/orbit_settings.png)

**Tools → Test Dark Scaling** — checks whether your camera's darks scale well before you turn on dark scaling. Choose a master bias, a longer master dark and a shorter master dark (same gain, offset, binning and temperature). The longer dark is scaled down to the shorter one's exposure and compared with the real shorter dark in seven 200 × 200 pixel regions: the centre, the four corners and the left and right edges, each about 50 pixels in from the edge. For each region it shows the sigma-clipped mean of:

- **Scaled error** — the scaled longer dark minus the real shorter dark.
- **Unscaled error** — the longer dark used as it is, minus the real shorter dark.
- **Dark signal** — the shorter dark minus the bias.

Scaling works when the scaled error is well under 1 ADU everywhere, including the corners and edges where amplifier glow shows. The test warns if the "bias" is not a bias frame, or if the "longer" dark is in fact shorter (which would scale up).

**Tools → Diagnostics** — the session log: every Activity Log line plus a few technical ones, written to `logs\FITSCalibrator_diagnostics_<date>_<time>.log` in that folder. It also records what you do, in lines marked `[UI]`: each button, checkbox and radio-button click, menu choice, tab change, drop-down choice, file or folder picked, and typed field (its new and old value, when you leave it changed), and each window opened and closed. These lines are in the session log only, not the Activity Log. Each Test Dark Scaling run is logged in full: the three files, the region table and any warnings. The last 5 sessions are kept (the current one included); older logs are deleted when FITS Calibrator starts. Pause stops the view from scrolling, Load Previous Log opens an earlier session's log, and Save Log saves a copy.

![Tools → Diagnostics: the session log, with [UI] lines for each action](Docs/images/diagnostics.png)

**Help → Support** — how to get help: the support email address (**Copy** it and paste it into your own email app), and a **Submit Feedback** button for suspected bugs and feature ideas.

**Help → Submit Feedback** — sends a bug report or feature request to the project's GitHub page (it is publicly visible). Choose the **Type**, add an optional one-line **Summary**, describe the problem or idea in **Description**, and give a **Contact email** (both required). If you add your **GitHub username**, you are @mentioned on the issue, so GitHub tells you when it is updated or closed. The version and operating system are added for you. Then save the session log (Tools → Diagnostics → Save Log) and email it, so the problem can be investigated.

**Help → Check for Updates / Previous Versions** — FITS Calibrator checks GitHub for a newer version. **Update Now** downloads the new version, checks its signature, installs it and reopens FITS Calibrator, on Windows (a copy from the installer), macOS and Linux. Your settings are kept. It waits until nothing is running: stop Monitor, Process Existing Files and any Orbit session first. **Download** saves the new version for you to install yourself; the Windows zip is updated this way.

Update Now refuses, says why and changes nothing when the download's signature is missing or wrong, when FITS Calibrator isn't allowed to replace its own folder (installed by another user, for example), when another FITS Calibrator window is open from the same copy (macOS and Linux), or when its folder on Linux also holds files that aren't its own. On macOS and Linux, each update is recorded in `logs/update.log` in the settings folder.

## 10. Tips and Troubleshooting

- **Nothing happens when a frame arrives.** Check that Monitor is Watching and that the frame is inside the Input Directory (or a subfolder) and has a `.fits`, `.fit`, `.fts` or `.fz` extension.
- **"Skipped … calibration frames".** Those files are bias, dark or flat frames, or are named like one (Section 6). If they are lights, rename the file or folder.
- **NINA says FITS Calibrator isn't running with Orbit connections allowed.** Open FITS Calibrator on the same computer and tick Tools → Settings → Orbit → Allow Orbit connections.
- **NINA says FITS Calibrator on another computer isn't answering.** Check that FITS Calibrator is open there with both Orbit boxes ticked, and that Windows Firewall there allows it on private networks. If NINA's Find shows nothing, type the computer's IP address and the port shown in Settings → Orbit, for example `192.168.1.20:47611`.
- **Every frame fails to plate-solve.** Check that the status lines on the Plate Solve tab show ✓. If they do, the header RA/DEC is probably wrong: with ASTAP as one of the solvers, leave the blind search ticked, or fix the mount's pointing.
- **Some frames fail with one solver.** Choose the other solver as the fallback.
- **"✗ Missing calibration master".** A ticked master file is missing (often moved or renamed) or a raw-frames folder is missing or empty. The Errors & Warnings panel names it.
- **"✗ Cannot create the Output Directory".** The Output Directory could not be created, for example on a drive that isn't connected or in a folder you can't write to. The Errors & Warnings panel gives the reason.
- **Calibrated frames look wrong.** Check that the dark matches the lights' exposure (or that dark scaling is on), that the flat is of the same filter and optical setup, and that Bias is not also ticked (without scaling) with a dark that still contains the bias.
- **"Calibration masters don't match the light frames".** The header check found a difference (Section 4). Choose the right master, or use a dark library. Proceed anyway only when you know the difference doesn't matter (for example a header written without `SET-TEMP`).
- **"No master flat in the flat library matches …".** No flat in the library has that filter, gain, offset, binning and temperature. Build one, or untick the flat library and choose a flat.
- **"No master dark in the library matches …".** The library has no dark of that exposure, gain, offset, binning and temperature. Make one, or turn on dark scaling with a master bias.
- **"has no dark-flat subtracted".** The master flat has no `DFLATSUB` record. Tick Dark flats with a matching dark-flat, or rebuild the flat on the Master Frames tab (Section 7).
- **Is this master any good?** Open it on the QC tab (Section 8): ✓ means nothing looks wrong; each ⚠ says what to look at. To see what changed between an old and a new flat, compare them there.
- **Where does Browse open?** Each Browse button opens in its own field's place: the folder of the path in that field, or, if the field is empty, the folder that same Browse was last used in. It never opens in the folder another field last used. The first time, it opens in Documents.
- **"Not calibrated: … would be written as …, which … was already calibrated to in this run."** Two input frames have the same name apart from `.fz` (or sit in different subfolders), so they would share one output file. Rename or move one of them and process it again.
- **"… infinite pixels (usually where the master flat is 0) stored as blank (NaN)"** The master flat has pixels that are exactly 0, so the calibrated light is infinite there. Those pixels are blank in the compressed file. Check the flat on the QC tab.
- **"Compression failed … The uncompressed calibrated file was kept."** The compressed copy could not be written or did not read back exactly as expected (the reason follows). Nothing was lost: the `_CAL.fits` is still there.
- **"… is compressed with HCOMPRESS_1 (or PLIO_1), which FITS Calibrator does not read".** Save the frames with RICE, GZIP1 or GZIP2 instead (in NINA's file settings), or uncompress them with funpack.
- **Coming from 2.x.** File → Import 2.x Settings. Version 3.0 keeps its settings in `%AppData%\FITSCalibrator`, not beside the program, and writes the log there too.

---

## Appendix A. Calibration Methods

Version 3.0 does in C# exactly what version 2.x did through Python's ccdproc, astropy and numpy, down to the order of the arithmetic and the floating-point precision. On a test night (ASI183MM, V filter, a master dark and flat) the calibrated frames were byte-for-byte identical to version 2.2.3's, and so was a master flat built from 15 raw flats.

### Reading frames

A light frame is read from the first header-and-data unit that holds a two-dimensional image, so frames whose image is in an extension work too. Integer data is scaled with `BZERO` and `BSCALE` (a 16-bit unsigned camera frame is stored with `BZERO = 32768`). The light frame is converted to 32-bit floating point before calibration. A tile-compressed (`.fz`) image is decompressed following the FITS Tile Compression Convention as CFITSIO implements it (RICE_1, GZIP_1 and GZIP_2, any tile size; quantized floats restored with `ZSCALE`, `ZZERO` and the subtractive-dither sequence; `ZBLANK` pixels become NaN). A compressed cube (more than one image plane) is refused, as an uncompressed one is. Its header is the image header the compressed table stands for: the table's own keywords (`ZIMAGE`, `ZCMPTYPE`, `TFORMn` and so on) are left out, and `BITPIX`/`NAXISn` come from `ZBITPIX`/`ZNAXISn`.

### Combining a master (raw frame folders and the Master Frames tab)

For each pixel, across the stack of frames:

1. **Clipping** — the centre is the median of the values (the mean of the middle two for an even count), and the spread is the standard deviation about their mean (population, divided by N). Values below centre − σ × spread or above centre + σ × spread are rejected. This is one pass, not repeated. σ is 5 for masters built from raw frame folders at the start of a run, and your Sigma clip value (default 3.0) on the Master Frames tab.
2. **Combining** — the master pixel is the median of the values that remain, or, with Combine: Mean (Master Frames tab, or Raw frame folders on the Data tab), their mean. If every value is rejected (practically impossible with three or more frames), the pixel is set to NaN.

Each master is combined from its own raw frames only: a master dark is not bias-subtracted. A master flat is not dark-subtracted unless dark flats (or a bias plus a scaled dark) are chosen; then that frame is subtracted from each raw flat, in 64-bit floating point, before the clipping. The combination is done in 64-bit floating point; a saved master is written as 32-bit floating point.

### Calibrating a light frame

- **Bias**: light − master bias.
- **Dark**: light − master dark. Version 2.x passed equal (1-second) exposures to ccdproc's dark subtraction, so the dark is never scaled; 3.0 does the same unless dark scaling is on.
- **Scaled dark** (dark scaling on): light − [bias + (dark − bias) × k], with k = (t_light − t_bias) / (t_dark − t_bias) from the `EXPTIME` (or `EXPOSURE`) keywords. The scaled dark is built in 64-bit floating point. No separate bias step is applied. The output records `DARKFILE`, `DARKEXP`, `DARKSCAL` and `BIASFILE`.
- **Dark-flat** (dark flats on): before the flat correct, master flat − master dark-flat (Master files), or each raw flat − master dark-flat before combining (Raw frame folders).
- **Flat**: light ÷ (master flat ÷ mean of the master flat). The mean is taken over every pixel of the flat.

Bias, dark and flat are applied in that order. The arithmetic is done in 32-bit floating point when the masters are 32-bit floating-point files (as saved masters are), and in 64-bit floating point when a master is an integer file or was combined at the start of the run, just as numpy did in version 2.x. The mean of the flat is summed in numpy's order (pairwise, in 8192-value blocks for a big-endian file), so it matches to the last bit.

### Output file

The calibrated frame is written as a single 32-bit floating-point image (`BITPIX = -32`), so AstroImageJ and similar tools read it directly. Its header is the light frame's header, in its original order, with `BZERO`, `BSCALE` and `EXTEND` removed and these lines added at the end, as ccdproc wrote them:

```
HIERARCH SUBTRACT_BIAS = 'subbias ' / Shortened name for ccdproc command
SUBBIAS = 'ccd=<CCDData>, master=<CCDData>'
HIERARCH SUBTRACT_DARK = 'subdark ' / Shortened name for ccdproc command
SUBDARK = 'ccd=<CCDData>, master=<CCDData>, dark_exposure=1.0 s, &'
CONTINUE  'data_exposure=1.0 s, scale=True'
HIERARCH FLAT_CORRECT = 'flatcor ' / Shortened name for ccdproc command
FLATCOR = 'ccd=<CCDData>, flat=<CCDData>'
```

(only the lines for the corrections that were applied). With a dark library, dark scaling or the flat library, the masters used are also recorded: `DARKFILE` (with `DARKEXP`, `DARKSCAL` and `BIASFILE` when scaled) and `FLATFILE`. The file is written to a temporary name first and renamed when complete, so a half-written `_CAL.fits` never appears.

With **Compress calibrated lights** on, the plate-solved `_CAL.fits` is then rewritten as `_CAL.fits.fz`: an empty primary header and a `BINTABLE` extension holding the image, one tile per row (`ZTILE1` = width, `ZTILE2` = 1), with every card of the `_CAL.fits` header kept in order. Floating-point pixels are quantized as CFITSIO's `fits_quantize_float` does: the row's noise is the smallest of CFITSIO's three MAD-based estimates (from 2nd-, 3rd- and 5th-order differences of pixels two apart), the step is noise ÷ level (`ZSCALE`), the zero point is the row minimum rounded to a whole number of steps (`ZZERO`), and the dither uses CFITSIO's random sequence with `ZDITHER0` taken from the file name, so a re-run writes the same file. NaN pixels are stored as `ZBLANK` (−2147483647), and so are ±Infinity pixels, which CFITSIO's quantizer doesn't handle (they would make the row's range, and so its step, infinite). A row with no measurable noise is given a step of 10⁻⁷ of its value, so it is kept practically exactly.

### Plate solving

ASTAP is run as `astap -f <file> -r <radius> -update`, and for the blind search `astap -f <file> -r 180 -update -fov 0`. A frame counts as solved when ASTAP's `.ini` file contains `PLTSOLVD=T`; ASTAP's `.ini` and `.wcs` side files are then deleted.

StarFix is run as `PySolver/solve/solve <file> -r <radius> --json` from its install folder, with its Gaia catalog folder (read from StarFix's own settings) passed in the `STARFIX_GAIA_CATALOG_DIR` environment variable. A frame counts as solved when it exits normally and prints its result; it writes the WCS and `PLTSOLVD = T` into the file itself.

After a successful solve, the `RA` and `DEC` header values are replaced by the image centre's position, worked out from the WCS (TAN projection) at pixel ((NAXIS1 + 1)/2, (NAXIS2 + 1)/2). ASTAP puts its reference pixel at the centre, so for ASTAP this is exactly `CRVAL1` and `CRVAL2`, as in version 2.x; StarFix puts its reference pixel elsewhere, so `CRVAL` alone would be off by a few arcminutes.

## References

1. ASTAP, the Astrometric STAcking Program, by Han Kleijn. [hnsky.org/astap.htm](https://www.hnsky.org/astap.htm)
2. StarFix, offline plate solving against Gaia DR3. [github.com/ArtTrail/StarFix](https://github.com/ArtTrail/StarFix)
3. Gaia Collaboration, Vallenari, A. et al. (2023), Gaia Data Release 3: Summary of the content and survey properties, A&A 674, A1.
4. Craig, M. et al., ccdproc: CCD data reduction software (Astropy affiliated package). The methods FITS Calibrator 2.x used and 3.0 reproduces. [ccdproc.readthedocs.io](https://ccdproc.readthedocs.io)
5. Astropy Collaboration (2022), The Astropy Project: Sustaining and Growing a Community-oriented Open-source Project and the Latest Major Release (v5.0) of the Core Package, ApJ 935, 167. [astropy.org](https://www.astropy.org)
6. Harris, C. R. et al. (2020), Array programming with NumPy, Nature 585, 357. [numpy.org](https://numpy.org)
7. Pence, W. D. et al. (2010), Definition of the Flexible Image Transport System (FITS), version 3.0, A&A 524, A42; and the FITS Standard 4.0. [fits.gsfc.nasa.gov](https://fits.gsfc.nasa.gov/fits_standard.html)
8. AAVSO Guide to CCD/CMOS Photometry, version 1.0 (2022), chapter 4 (calibration frames). [aavso.org](https://www.aavso.org)
9. Pence, W. D., Seaman, R., & White, R. L. (2009), Lossless Astronomical Image Compression and the Effects of Noise, PASP 121, 414. [arXiv:0903.2140](https://arxiv.org/abs/0903.2140)
10. Pence, W. D., White, R. L., & Seaman, R. (2010), Optimal Compression of Floating-Point Astronomical Images Without Significant Loss of Information, PASP 122, 1065. [arXiv:1007.1179](https://arxiv.org/abs/1007.1179)
11. FITS Tiled Image Compression Convention, NASA FITS Support Office. [fits.gsfc.nasa.gov/registry/tilecompression.html](https://fits.gsfc.nasa.gov/registry/tilecompression.html)
12. NASA HEASARC, fpack/funpack documentation. [heasarc.gsfc.nasa.gov/docs/software/fitsio/fpack/fpack.html](https://heasarc.gsfc.nasa.gov/docs/software/fitsio/fpack/fpack.html)
