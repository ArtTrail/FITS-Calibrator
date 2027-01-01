namespace FitsCalibrator.Services;

/// <summary>Single source of truth for the Revision History window (and the What's New popup's fallback when WhatsNewData has no entry) —
/// edit entries here (newest first), not in the view. Each bullet begins with "• ".</summary>
public sealed record RevisionEntry(string Version, string Date, string[] Bullets)
{
    public string Header => string.IsNullOrEmpty(Date) ? $"v{Version}" : $"v{Version}  —  {Date}";
}

public static class RevisionHistoryData
{
    public static readonly RevisionEntry[] All =
    [
        new("3.2.0", "",
        [
            "• New (#35): Orbit, the link between ArtTrail apps. With Tools → Settings → Orbit → Allow Orbit connections ticked (off by default), another app can ask FITS Calibrator to watch a folder. The Live Calibration plugin for NINA does this at the start of a target and ends the session after it.",
            "• NINA can be on another computer: tick Allow Orbit connections from other computers, press Pair a Computer and type the code in NINA. The connection is encrypted, only paired computers on the local network are answered, and either side can unpair.",
            "• An Orbit session uses the masters, plate solving and output settings the Data and Plate Solve tabs have when it opens, and changes none of them. It calibrates only the frames that arrive after it was opened: earlier nights in the same folder are left alone. Several sessions can be open at once. The Run tab lists them with their counts.",
            "• A session ends when the other app ends it, or with the End button on the Run tab. The frames it has are finished first, and the log gives the totals. Settings → Orbit can also end sessions that get no new frames; that is off unless you tick it. If the lights don't match the masters, that session stops and the others carry on.",
            "• In a session, a frame whose file goes away before its turn (the network connection dropped, or its folder was renamed) is processed when it is found again. One that never comes back is counted as failed and named.",
            "• Fixed (#36): bias, dark, flat and dark-flat frames under the input folder were calibrated as if they were lights. They are now skipped: when IMAGETYP says so, and also when IMAGETYP says light (or is missing) but the file name, or a folder between the input folder and the file, has the word bias, dark, flat or dark-flat. A LIGHT folder nearer the file settles it, so a target folder called Dark Nebula is safe. This applies to Process Existing Files, Monitor, the Batch and Check Masters, with or without calibration.",
            "• Skipped calibration frames are named in Errors & Warnings with the reason, and counted in the status line and in a new summary line at the end of each run.",
            "• New (#34): Update Now works on macOS and Linux too. It downloads the new version, checks its signature, product and version, swaps it in and reopens FITS Calibrator; if the swap fails, the old version is put back. 3.2.0 itself has to be installed by hand there, since older versions can't do this.",
            "• Changed: Update Now waits until nothing is running, and says so, instead of closing FITS Calibrator during a run. Closing the window during the download stops the update first. The Windows installer's product and version are checked as well as its signature.",
            "• Changed: the Linux download is a .tar.gz holding one folder. A newer release with no file for your system is now shown, with a link to its page, instead of 'up to date'.",
            "• Changed: Start Monitoring refuses a folder that an open Orbit session is already watching, and the other way round, so no frame is calibrated twice.",
            "• Changed: on the Run tab the list of folders scrolls when it is long, so the logs stay in view in a small window.",
        ]),
        new("3.1.0", "2026-12-27",
        [
            "• New (#30, #31): reads tile-compressed FITS (.fz, .fits.fz): RICE_1, GZIP_1 and GZIP_2, the types NINA writes as RICE, GZIP1 and GZIP2, for integer camera frames and rounded (quantized) floating-point frames. Lights, darks, flats, bias frames and masters can all be .fz, on every tab, in a Batch and in the folder watcher. Pixels are identical to what astropy reads. HCOMPRESS_1 and PLIO_1 are not supported and are reported with a clear message.",
            "• New (#30, #31): Compress calibrated lights on the Data tab. None (the default) keeps <frame>_CAL.fits. RICE_1 (NASA-preferred: HEASARC's recommended standard, fpack's default), GZIP_2 or GZIP_1 save <frame>_CAL.fits.fz instead: on an ASI183 frame RICE_1 is 77 → 16.8 MB, 4.6× smaller. Pixels are rounded to 1/16 of the background noise (the Rounding level), with SUBTRACTIVE_DITHER_2 dither so the rounding is unbiased and exact zeros stay zero; GZIP can also be lossless.",
            "• Safety: each calibrated frame is plate-solved first, then compressed, read back and checked pixel by pixel (within half a rounding step, NaNs and zeros kept). Only then is the uncompressed copy deleted; if anything fails, it stays and the log says why. The log gives the sizes before and after.",
            "• A compressed raw frame is not plate-solved in place (Calibration off), since solving writes into its header. Start refuses if the input folder already holds .fz frames, and one that arrives later is skipped with a log message. With Calibration on, the calibrated copy is solved as usual.",
            "• Fixed: a light whose name matches another apart from .fz (light.fits and light.fits.fz), or the same name in two subfolders or in two Batch rows with the same output folder, was saved over the first one's calibrated file. Now the second is not calibrated or plate-solved, its raw file is left unchanged, and the log names both frames.",
            "• Fixed: a calibrated light with infinite pixels (where the master flat is 0) could not be compressed with rounding, so every frame of the night failed compression. Those pixels are now saved as blank (NaN), and the log says how many; lossless GZIP keeps them.",
            "• Fixed: a compressed image cube (more than one plane) was read as its first plane. It is now refused, as an uncompressed cube is.",
            "• Changed: Start's check for compressed frames (Calibration off, plate solving on) stops at the first .fz it finds and names it, instead of listing and counting the whole folder, and a folder that can't be read no longer stops Start: each .fz frame is still refused when it comes to be solved.",
            "• Changed: the Run tab's Night plan is now called Batch. Your saved list of folders is kept.",
            "• New: Help → Support. A small window with the support email address, with a Copy button to paste it into your own email app, and a button that opens Submit Feedback for suspected bugs and feature ideas.",
            "• Changed: every window and message box has its buttons in the same place, at the bottom right, below a thin line. Settings windows end with Cancel then Save; information windows with a single Close or OK. When a window scrolls, its buttons stay visible below the scrolling area. The sub-windows use the main window's compact spacing, and each can be made smaller without cutting anything off. The message box for a Schedule Start time that has passed now also has a Cancel button.",
            "• Changed: the first-launch \"What's New\" popup is now a short list: the version's highlights first and emphasized, then a few brief other items, with the details left to Help → Revision History. Before, it showed this version's full Revision History entries.",
            "• The User Guide has a new section, Compressed FITS (.fz), and four new references (Pence et al. 2009 and 2010, the FITS Tiled Image Compression Convention, HEASARC's fpack documentation).",
        ]),
        new("3.0.0", "2026-12-11",
        [
            "• New: FITS Calibrator is now a native C# application, like StarFix, VariLab and TransitLab. It no longer needs Python, astropy or ccdproc, starts in a moment, and runs on Windows, macOS (Apple silicon and Intel) and Linux.",
            "• Same results: calibration does exactly what the Python versions did. Bias subtract, dark subtract and flat correct (divided by the flat's mean) run in the same order with the same arithmetic. Masters are combined with the same one-pass 5σ (or your σ) clipped median. Output files are float32 with the same header, including ccdproc's history keywords. On a test night (M15, V), calibrated frames and a saved master flat were byte-for-byte identical to version 2.2.3's.",
            "• Faster: on the test night a full-size ASI183 frame calibrated in 0.2–2 s (mostly the time to read it from the network drive), and 15 raw flats already on disk combined into a master in under 2 s, using all processor cores. Large stacks are combined a strip of rows at a time, so memory use stays modest.",
            "• New (#10): StarFix plate solving. On the Plate Solve tab choose the Primary solver (ASTAP or StarFix) and an optional Fallback solver (the other one), tried on a frame only when the primary fails on it. The ASTAP blind search, when ticked, is now the last attempt, after both solvers' normal searches. The Activity Log says which solver solved each frame.",
            "• Changed: the ASTAP executable, and the new StarFix install folder, are set in Tools → Settings → Plate Solvers (Auto-detect, Browse, Download, and a status line for each solver and its catalog). Tools → Settings → General holds the update and config-folder settings. The Plate Solve tab keeps the solver choice, search radius and blind search.",
            "• Changed: after a solve, the header's RA and DEC are set to the image centre worked out from the WCS. For ASTAP this is CRVAL1/CRVAL2 exactly, as before; StarFix's reference pixel is not at the centre, so its CRVAL would be a few arcminutes off.",
            "• New (#9): dark flats. Tick Dark flats on the Data tab to subtract a matching dark-flat from the flats (from the master flat with Master files, or from each raw flat before combining with Raw frame folders). A dark-flat that doesn't match the flats' exposure, gain, offset, binning or temperature stops the run with an error. A master flat without a DFLATSUB record gets a warning in the log only.",
            "• New (#9): the Master Frames tab has a Dark flats frame type, and for Flats a choice of what to subtract from each flat before combining: dark flats (master file or raw folder), a master bias plus a master dark scaled down to the flat exposure, or nothing (with a warning). The master flat records what was subtracted (DFLATSUB). To fix a master flat made earlier, put it alone in a folder and build it with dark flats.",
            "• New (#15): header check. Before calibrating, the masters' headers are compared with the lights' (exposure, gain, offset, binning, readout mode, temperature, filter, size). Process Existing Files lists any mismatch and asks (Cancel by default, or Proceed anyway); Monitor and a scheduled start stop and log it. The check runs again when a frame of a new setup arrives while monitoring.",
            "• New (#15): dark library. In Master files mode, point Darks at a folder of master darks and each light gets the one that matches its exposure, gain, offset, binning and temperature. A light with no matching dark is not calibrated and the log says why. The dark used is recorded in DARKFILE.",
            "• New (#15): optional dark scaling (AAVSO's scaled-dark technique). A longer master dark is scaled down to each light's exposure with a real master bias: light − [bias + (dark − bias) × k]. Darks are never scaled up, and a short master dark is not accepted as the bias. The output records DARKFILE, DARKEXP, DARKSCAL and BIASFILE. Off by default; unscaled calibration is unchanged.",
            "• New: Master Frames has a Combine choice: Mean or Median (what 2.x always did) of the values that survive sigma clipping. Use Mean for bias frames, dark-flats and darks from cameras that write in coarse steps. For example, a 12-bit camera saved as 16-bit uses 16-ADU steps, and the median of a bias stack snaps to one step: 272 instead of the true 274.2 ADU on a test of 100 bias frames.",
            "• New (#15): Tools → Test Dark Scaling scales one of your master darks to another's exposure and shows the error, region by region (centre, corners, edges), against the real one, so you can see whether scaling works for your camera before you use it.",
            "• New (#16): the User Guide has a Calibration Walkthrough, a step-by-step guide to making a full set of masters (bias, dark-flats, corrected flats and a long dark for scaling) and calibrating with them.",
            "• New (#16): Help → Save User Guide as PDF saves the User Guide as a PDF to read or print.",
            "• New: [?] buttons beside each section heading open a short plain-language explanation of that section (Directories, Calibration, dark and flat libraries and scaling, Plate Solve, Monitor, Process Existing Files, Master Frames, Median or Mean, flats subtraction, Test Dark Scaling), and every Browse, Start and Build button and frame-type choice has a tooltip.",
            "• New (#17): flat library. On the Data tab, with Master files, tick \"Flats: use a flat library folder\" and point Flats at a folder of master flats, one per filter. Each light gets the flat for its filter (and gain, offset, binning and temperature), so a night of several filters is calibrated in one run. The calibrated file records the flat used (FLATFILE). Uncorrected flats can be paired with a folder of master dark-flats, picked by each flat's exposure.",
            "• New (#18): Master Frames can build one master from each subfolder of Source Frames (for example one folder per filter or per dark exposure) in one go.",
            "• New (#19): a line under each master on the Data tab shows what it is (exposure, filter, gain, temperature, how it was combined) or ✗ when it is missing or wrong, so a moved master is seen before a run. It refreshes whenever you return to the window.",
            "• New (#20): Run tab → Check Masters compares the masters with every light in the Input Directory without calibrating anything.",
            "• New (#21): after each master is built, the log shows a quality summary (level, noise, hot pixels, centre/corner levels, vignetting for flats) and warns about NaN pixels, a quantised median master, an under-exposed or saturated flat, strong vignetting, too few frames, or a bias or dark-flat level unlike the others of its setup.",
            "• New (#22): with Raw frame folders on the Data tab, Combine chooses Mean or Median for the masters built at the start of a run, like Combine on the Master Frames tab. The run log says which was used.",
            "• New (#23): a QC (Quality Check) tab. Browse to any master, from FITS Calibrator or other software, to see its header, statistics, region levels, a stretched preview, a histogram and a verdict (✓ fit to use, or ⚠ what to look at). It can also compare two masters of the same size: two flats as a % difference (dust that moved, gradients), anything else in ADU (a dark against the bias shows the dark current). The file is only read, never changed.",
            "• New: Set Up Scaled Darks, a step-by-step wizard on the Data tab. It checks the master bias (a real bias), the long master dark (matches the bias, and is at least as long as the longest light in the Input Directory) and the flats (corrected with a dark-flat, one for each of the lights' filters), shows what it will set, and then sets the Data tab for scaled darks. Cancel changes nothing.",
            "• New: 'Put calibrated lights in a folder for each filter' on the Data tab. Calibrated lights go into Calibrated\\V\\, Calibrated\\R\\ and so on, named after the FILTER in each light's header; a light with no FILTER goes into Calibrated\\No filter\\. Off by default.",
            "• Mouse-wheel scrolling over a text box, list or table now scrolls only that box and stops at its end, instead of going on to scroll the page around it. (#24)",
            "• New look: a more compact, professional layout. Smaller text, fields and buttons (Segoe UI), quieter grey buttons with only the main actions in colour, tighter spacing, and single-spaced logs that show about three times as many lines. Colours and the place of everything are unchanged.",
            "• New: Pop Out button on the Activity Log, to open it in a window of its own (resize it, or move it to another screen). It shows the same lines, live.",
            "• New: Night plan on the Run tab, for a night with several targets. Add a row per target (its folder of lights and its output folder); Monitor watches them all at once, Process Existing Files goes through them in turn, and Check Masters checks them all. The masters are loaded once and shared; with scaled darks and a flat library each target's exposures and filters are matched frame by frame. A folder that doesn't exist yet is waited for, a folder whose lights don't match the masters stops alone while the others carry on, and every log line says which target it is about. The rows are saved for the next night.",
            "• Changed: Combine now defaults to Mean, on the Master Frames tab and for Raw frame folders. A median of low-noise frames from cameras that write in coarse steps (bias, dark-flats, darks) snaps to one step and loses the true level; sigma clipping already removes outliers, so the median gains nothing. Choose Median to match masters made by 2.x, which always used it.",
            "• New (#11): each Browse button remembers its own folder. It opens where that field's path is or, when the field is empty, where that same Browse was last used, never in the folder another field last used. The QC tab no longer starts in the flat or Master Frames folder.",
            "• New: the session log (Tools → Diagnostics) records what you do: every button, checkbox and menu click, tab change, file or folder picked, and field you change (new and old value), and each window opened and closed. Each Test Dark Scaling run is logged in full (the three files, the region table and any warnings). The last 5 session logs are kept.",
            "• Fixed: the ASTAP catalog check only recognised some catalogs (H17/H18/H19, D05, D80, …) and reported \"No catalog found\" beside a D20 or D50 installation. It now also recognises D20, D50, G05 and V50.",
            "• Fixed (#14, also in 2.2.3): a calibration master that no longer exists (for example moved to another folder) was skipped silently, and every frame was still reported Calibrated without it. Now, if any enabled master (dark, flat or bias) is missing or unreadable, or a raw-frames folder is missing or empty, calibration stops before processing any frame. The log names the missing file, and the status shows \"✗ Missing calibration master\". Monitoring also stops watching.",
            "• Changed: new layout matching the other apps — Data, Plate Solve, Run and Master Frames tabs, a File / Tools / Help menu bar, a searchable User Guide, Revision History, Quick Start, About, Submit Feedback, Check for Updates and Previous Versions. Create Master Cal Files is now its own Master Frames tab with its own source and output folders, instead of a mode switch that reused the Data tab's folders.",
            "• New: File → Import 2.x Settings copies your folders, masters, ASTAP path and schedule from a FITS Calibrator 2.x settings file.",
            "• Changed: the activity log is now the session log (Tools → Diagnostics, kept for the last 5 sessions in %AppData%\\FITSCalibrator\\logs), and the Run tab shows it live with a separate Errors & Warnings panel.",
            "• New: a frame that is not the same size as a master now fails with a clear message (\"the master flat is 5496×3672 but this frame is …\") instead of a numpy broadcasting error. Tile-compressed (.fz) frames are reported as not supported instead of failing obscurely.",
        ]),
        new("2.2.3", "2026-12-08",
        [
            "• Fixed (#14): a calibration master file that no longer exists (e.g. moved to another folder) was skipped silently — no warning — and every frame was still reported Calibrated without it. Now, if any enabled master (dark, flat or bias) is missing or unreadable, or a raw-frames folder is missing or empty, calibration stops before processing any frame, the log names the missing file, and the status shows \"✗ Missing calibration master\". Monitoring also stops watching.",
        ]),
        new("2.2.2", "2026-08-29",
        [
            "• Platesolve now retries a failed directed solve with a full blind (180°, auto-FOV) search before giving up, via a new \"Retry with full blind search if directed solve fails\" toggle (default on). Fixes a case where every frame in a session failed to solve because the FITS header's RA/DEC was significantly wrong (mount sync/pointing error), which put the true field outside the directed search's radius — ASTAP and the star catalog were never the problem.",
            "• On a successful solve, the FITS header's RA/DEC keywords are now overwritten with the solved field-center position. ASTAP's -update only ever added WCS keywords (CRVAL/CD/CRPIX/CTYPE) and never corrected RA/DEC itself, so a bad header RA/DEC previously survived even a successful solve unchanged.",
            "• Platesolve no longer writes a separate '_WCS.fits' copy — it now solves the file in place (the _CAL.fits file if Calibration is on, otherwise the original input file directly), so no duplicate files are created on disk.",
        ]),
        new("2.2.1", "2026-07-26",
        [
            "• Reorganized into Data / Control tabs; window size reduced ~40% overall.",
            "• Added an ASTAP install helper: Auto-detect, Download ASTAP button, and live executable-found / catalog-found status lines.",
            "• Darks/Flats/Bias Browse dialogs now remember each field's own last-used folder or file, instead of sharing whatever was last browsed for Input Directory.",
            "• Fixed: Schedule Stop could silently fail to stop monitoring at the set time.",
            "• Added a confirmation prompt when the Schedule Start time has already passed today, offering to start monitoring now or wait until tomorrow.",
            "• Fixed the Calibration section's algorithm note being clipped instead of wrapping at narrower window widths.",
            "• Added this Help menu (User Guide, Revision History, About).",
            "• Audited and expanded the User Guide, including a new Appendix documenting the exact Python packages and ccdproc methods used for calibration.",
        ]),
        new("2.2.0", "2026-03-28",
        [
            "• Added a \"Use master files\" toggle — point Darks/Flats/Bias directly at pre-made master FITS files instead of raw calibration frame folders.",
            "• Reduced font sizes and button padding throughout the GUI (~20% smaller).",
        ]),
        new("2.1.x", "",
        [
            "• Plate-solve integration via ASTAP.",
            "• Added Schedule Stop alongside the existing Schedule Start.",
        ]),
        new("2.0.0", "",
        [
            "• Full rewrite: Monitor (real-time folder watching) and Process Existing Files (one-shot batch) modes.",
        ]),
    ];
}
