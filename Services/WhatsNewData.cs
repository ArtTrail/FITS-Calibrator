using System.Linq;

namespace FitsCalibrator.Services;

/// <summary>
/// The first-launch "What's New" popup's short list for a version: the headline features first
/// (shown emphasized), then a few other one-liners. Kept deliberately brief (each item at most
/// 70 characters): the Revision History (RevisionHistoryData) has the details. A version with no
/// entry here falls back to its Rev History bullets, so a missing entry never hides the popup.
/// Same design as TransitLab 3.0.0's WhatsNewData.
/// </summary>
public sealed record WhatsNewEntry(string Version, string[] Highlights, string[] Other);

public static class WhatsNewData
{
    public const int MaxItemLength = 70;

    public static readonly WhatsNewEntry[] All =
    [
        new("3.2.0",
        [
            "Orbit: NINA can start and end calibration sessions by itself",
            "NINA can be on another computer: pair the two once with a code",
            "Darks, flats and bias among your lights are now skipped",
            "Update Now installs new versions on macOS and Linux too",
        ],
        [
            "Each run ends with a summary line in the log",
            "Run tab: the logs stay in view in a small window",
        ]),
        new("3.1.0",
        [
            "Batch: calibrate and plate-solve several targets in one run",
            "QC tab: check any master: statistics, preview and a verdict",
            "Scaled darks: one long master dark calibrates every exposure",
            "Set Up Scaled Darks wizard: checks your masters, sets the Data tab",
            "Master flats corrected with dark-flats, built on Master Frames",
            "Reads compressed .fz frames (RICE_1, GZIP_1, GZIP_2)",
            "Saves calibrated lights compressed (.fits.fz), checked",
            "Help → Support: the support email, with a Copy button",
        ],
        [
            "The Run tab's Night plan is now called Batch",
            "Buttons in the same place in every window",
            "Lights with the same name no longer overwrite each other",
            "Frames with infinite pixels now compress",
            "User Guide: new Compressed FITS (.fz) section",
        ]),
    ];

    public static WhatsNewEntry? For(string version) =>
        All.FirstOrDefault(e => e.Version == version);
}
