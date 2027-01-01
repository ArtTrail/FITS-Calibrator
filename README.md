# FITS Calibrator

Calibrates astronomical light frames with master bias, darks and flats, and plate-solves them with
[ASTAP](https://www.hnsky.org/astap.htm) or [StarFix](https://github.com/ArtTrail/StarFix) (either one, or one as a
fallback for the other). It works on every frame already in a folder, or on each new frame as the capture program saves it,
with a scheduled start and stop for unattended nights. It also builds and quality-checks master frames.

Version 3.0 is a native C#/Avalonia application for Windows, macOS (Apple silicon and Intel) and Linux, and no longer needs
Python. Its calibration reproduces version 2.x (Python/ccdproc) exactly; see the User Guide's Appendix A.

![Run tab](Docs/images/run_tab.png)

## Features

- **Calibration with master files or raw frames:** bias, darks, flats and dark flats. Raw frame folders are combined into
  masters each time a run starts, with a sigma-clipped mean or median.
- **Scaled darks:** one long master dark plus a master bias, scaled down to each light's exposure. The **Set Up Scaled Darks**
  wizard picks and checks the masters step by step and fills in the Data tab.
- **Dark and flat libraries:** each light gets the master dark for its exposure and the master flat for its filter, so a
  whole multi-filter night calibrates in one run. Optionally, calibrated lights go into a folder for each filter.
- **Batch:** watch or process several target folders in one run, each with its own output folder. A folder whose lights
  don't match the masters stops on its own while the others carry on.
- **Works with NINA:** over Orbit, the Live Calibration plugin for NINA starts a calibration session for each target and
  ends it, on the same computer or a paired one (off by default).
- **Header check before anything is written:** exposure, gain, offset, binning, temperature, filter and size of the masters
  are compared with the lights. **Check Masters** runs the check on its own.
- **Plate solving** with ASTAP and/or StarFix, plus an optional ASTAP blind search as a last resort. The solved RA/DEC is
  written back to the header.
- **Compressed FITS (.fz):** reads RICE_1, GZIP_1 and GZIP_2 tile-compressed frames (NINA's RICE, GZIP1, GZIP2), and can
  save calibrated lights as `_CAL.fits.fz` (RICE_1, the NASA-preferred HEASARC standard, by default): about 4.7× smaller,
  each file read back and verified before the uncompressed copy is deleted.
- **Master Frames tab:** build a master from a folder (or one per subfolder), with a quality summary after each build.
- **QC tab:** check any master (from FITS Calibrator or other software) for fitness, with statistics, a preview, a
  histogram, and a comparison with a second master.
- **Activity Log** that can pop out into its own window, plus a full session log (Tools → Diagnostics).

## Screenshots

**Batch:** several targets in one run.

![Batch](Docs/images/run_batch.png)

**Data tab:** directories, masters (each with a status line) and calibration options.

![Data tab](Docs/images/data_tab.png)

**Set Up Scaled Darks wizard**

![Scaled darks wizard](Docs/images/wizard_dark.png)

**QC tab:** checking a master flat and comparing it with an older one.

![QC tab](Docs/images/qc_tab.png)

**Plate Solve tab**

![Plate Solve tab](Docs/images/platesolve_tab.png)

**Master Frames tab:** building a master flat with dark flats.

![Master Frames tab](Docs/images/masters_flat_darkflats.png)

## Download

From the [latest release](https://github.com/ArtTrail/FITS-Calibrator/releases/latest):

| Platform | File |
|---|---|
| Windows (installer, self-updating) | `FITSCalibrator-Setup-v3.2.0.exe` |
| Windows (portable) | `FITSCalibrator-v3.2.0-win-x64.zip` |
| macOS, Apple silicon | `FITSCalibrator-v3.2.0-osx-arm64.dmg` |
| macOS, Intel | `FITSCalibrator-v3.2.0-osx-x64.dmg` |
| Linux | `FITSCalibrator-v3.2.0-linux-x64.tar.gz` |

On Linux, unpack it (`tar -xzf FITSCalibrator-v3.2.0-linux-x64.tar.gz`) and run `FITSCalibrator/FITSCalibrator`. Keep your own files out of that folder: an update replaces it.

**Updates:** when a new version is out, **Update Now** downloads it, checks its signature, installs it and reopens FITS Calibrator, on Windows (installer copies), macOS and Linux. On macOS and Linux this starts with version 3.2.0, so moving to 3.2.0 itself is a manual install.

The macOS app is ad-hoc signed, not notarized. The first time, open it with right-click → Open → Open.

Plate solving needs either ASTAP with one of its star catalogs, or StarFix with its Gaia catalog, installed separately.

## Documentation

In the app: Help → User Guide (it can also be saved as a PDF). Also in this repository:
[USER_GUIDE.md](USER_GUIDE.md) and [the PDF](Docs/FITSCalibrator_User_Guide.pdf).

## Building

[Orbit](https://github.com/ArtTrail/Orbit), the link between ArtTrail apps, is a git submodule: clone with `--recurse-submodules`.

```
dotnet build FITSCalibrator.csproj -c Release
dotnet publish FITSCalibrator.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/win-x64
```

- `installer/FITSCalibrator.iss` is the Inno Setup script for the Windows installer.
- `macos/publish_mac.sh` builds the macOS DMGs.
- `tools/pack_linux.py` packs the Linux release files (published as a folder, not a single file).
- Each release needs a `.sig` beside the Setup .exe, both DMGs and the .tar.gz. Update Now refuses a file without one.
- `tools/build_userguide_view.py` regenerates `Views/UserGuideView.axaml` from `USER_GUIDE.md`.
- `tools/build_userguide_pdf.py` rebuilds the PDF.
- `tools/make_icon.py` regenerates the icon.

The tests in `Tests/` are console programs (`dotnet run`):

- `Update` checks Update Now: the release list, the signature and version checks, and what makes it refuse. It installs nothing. The install step itself is tested on Linux and macOS with `FITSCalibrator --selftest-update <release list address> <version to act as>`.
- `Validation` compares the calibration engine with reference outputs from version 2.2.3, byte for byte. Run `Validation <data folder> <output folder>`. The data folder holds `inputs/` (3 raw lights, a master dark and flat, raw flats in `rawflats_R/`) and `ref/`, which `Tests/Validation/make_ref.py` makes by running the 2.2.3 Python source on those inputs.
- `Pipeline` runs the batch, missing-master and folder-watch paths end to end.
- `Features` covers the libraries, scaled darks, filter folders and the Batch.
- `FrameType` checks that bias, dark and flat frames under the input folder are not calibrated as lights.
- `Orbit` opens and ends watch sessions through the real Orbit client and server, with a scratch Orbit file.
- `Compression` covers .fz input through the pipeline, compressed output, master building from .fz frames and the folder watcher.

## Version history

The full history is in the app (Help → Revision History). Versions 2.x were Python/Tkinter; their source is in this
repository's history and in the `v2.2.x` tags.

## License

MIT. See [LICENSE](LICENSE).
