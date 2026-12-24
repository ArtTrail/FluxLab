using System.Collections.Generic;

namespace SimpleFitsViewer.Services;

/// <summary>
/// Single source of truth for the Revision History, mirroring TransitLab's
/// <c>Services/RevisionHistoryData.cs</c>: entries are data, rendered by RevisionHistoryView via an
/// ItemsControl, newest first. Keeping it as data (rather than hand-written XAML) means the same
/// list can later feed a first-launch "What's New" popup without the two drifting apart.
/// </summary>
/// <summary>One released version and its bullets. Top-level (not nested) so compiled XAML bindings
/// can name it as a DataType.</summary>
public record RevisionEntry(string Version, string Date, string[] Bullets)
{
    public string Header => $"v{Version}  —  {Date}";
}

public static class RevisionHistoryData
{
    public static IReadOnlyList<RevisionEntry> All { get; } = new[]
    {
        new RevisionEntry("3.0.0", "2026-12-19", new[]
        {
            "New: Help → Support shows the support email address with a Copy button, and points to Submit Feedback for bugs and feature ideas.",
            "Change: The Aperture Photometry pane is split into three tabs under a strip that is always visible (issue #36). The strip shows the Exposure Meter's verdict, Total electrons and Precision. Measure: Plate Solve, Find Target, Geometry and Results. Camera: Camera Profiles, Gain & Scaling, and Settings in use (the Gain, ADU scale and Full well source rows and Colour filter, moved from Results). Exposure: the Exposure Meter and Exposure Planner. The open tab is remembered, and an amber ! on the Camera tab flags a missing or carried-over gain, or a locked profile overriding the file's EGAIN.",
            "New: Find Target can search more catalogues (issue #35). Type a TOI (including unconfirmed ones), a TIC number, a Gaia DR3 source ID or an RA/Dec position, and it goes straight to the right place: TOIs and TIC numbers to the TESS Input Catalog (ExoFOP-TESS and MAST, J2000 positions), Gaia IDs to the Gaia archive, and positions are used as typed. A new 'Search in' selector (Auto by default) can force one catalogue: VSX, NASA Exoplanet Archive, ExoFOP-TESS, SIMBAD or Gaia DR3.",
            "Fix: If one Find Target catalogue timed out, the lookup stopped with 'Lookup failed' instead of trying the next catalogue. A timeout is now logged and the next catalogue is tried.",
            "New: The Exposure Planner now allows for the target's change in airmass during the run (issue #34). Enter 'Imaging until' (a clock time like 05:30 or a duration like 4h) and it finds the target's lowest airmass before then from the header's date, site and the target position, and adds the peak rise from better seeing (airmass^-1.2) and less extinction (k by filter, editable). For a GJ 3470 frame at airmass 1.23 crossing the meridian at 1.07, that is about 1.2× before any seeing margin. It also warns if a setting target's signal drops below your Target electrons.",
            "Change: New look (issue #28). FluxLab now uses the same compact dark style as FITS Calibrator 3.0.0 and the other ArtTrail apps -- the Nord colours, Segoe UI, flatter and tighter buttons and fields, a smaller header banner -- in every window, the main photometry window included. Text is not smaller: body text stays at 14 and nothing goes below 12.5; the User Guide and Revision History keep their large text. The aperture rings and histogram level lines keep their colours.",
            "New: Exposure Planner. The live Exposure Meter judges the frame in front of you; the planner answers a different question for unattended runs -- what exposure keeps the brightest pixel below a safe fraction of full well even after the seeing tightens later in the sequence (the usual reason a set-and-left exposure drifts into saturation). Measure a star and it recommends an exposure and flags the set-and-forget risk. Two modes via a toggle: Margin (you state how much the peak may rise, the default) or Best seeing (it derives that from your site's best seeing and the plate scale). In Best-seeing mode, if the frame you measured was already shot in better seeing than the value you entered, the peak cannot concentrate any further, so the planner tells you that rather than silently ignoring the change -- enter a tighter value to see it respond.",
            "Changed: the Exposure Meter and the Exposure Planner no longer give opposite advice on a bright target. The Meter will not suggest lengthening an exposure when reaching its signal target would push the star into saturation; instead it tells you the signal is already good and that more exposure would saturate, leaving the Planner as the set-and-forget authority on the safe exposure.",
            "New: FluxLab now checks for a newer version automatically on launch and tells you only when one is available -- being up to date, or offline, stays silent. Help > Check for Updates still works on demand.",
            "New: ASTAP can now be used as the plate solver, alongside StarFix. Choose the solver (and set ASTAP's path and optional image scale) in Tools > Plate Solver. ASTAP is a local, self-contained solver with its own star database.",
            "New: headless command-line mode (fluxlab-cli). Analyse a FITS frame without opening the GUI and get one JSON result -- aperture photometry (electrons, SNR, precision), the exposure-meter verdict, and the exposure-planner recommendation -- so an unattended or scripted workflow (for example a NINA step) can read FluxLab's exposure advice directly. Pick the target star by pixel, by RA/Dec via the frame's plate solution, or let it choose the brightest star near the centre. Run it with no arguments for the full option list.",
            "New: FluxLab remembers the camera profile you last used and re-selects and applies it on startup, so your usual rig's gain, ADU scale, full well and target are already in place.",
            "Changed: Submit Feedback has an optional GitHub username field. Provide it to be @mentioned on the issue, so you are subscribed and notified when it is updated or closed.",
            "Changed: the Exposure Meter's Signal bar now shows the measured SNR of the aperture next to the multiple of target (for example \"0.85x target · SNR 245\"). This SNR includes sky, read and dark noise, so it is usually below the photon-only figure the electron target implies (100,000 e- = SNR 316); the gap shows what the background is costing you.",
            "New: compressed FITS (.fz) now reads all three types N.I.N.A. offers that FluxLab supports -- RICE_1 (NASA's recommended standard), GZIP_1 and GZIP_2 (best for ASI183 raw frames) -- for integer and float frames, quantized or lossless, with null pixels and every tile layout, matching astropy pixel for pixel. GZIP_2 files and several float GZIP variants used to open empty. HCOMPRESS and PLIO are deliberately not supported and now say so instead of opening as an empty frame. New User Guide section: Compressed FITS (.fz), with references.",
            "Fixed: tile-compressed .fz files are now listed in File > Open, included by Open Directory, and accepted by drag-and-drop. FluxLab could already decode them, but those three paths only recognised .fits/.fit/.fts, so .fz files were hidden or silently skipped.",
            "Fixed: starting a new plate solve now clears the previous solve's status immediately, so a stale result or error no longer lingers next to a fresh attempt.",
            "Fixed: automatic aperture sizing on 12- and 14-bit cameras. The radius search multiplied stored pixel values by the header EGAIN, which is per real ADC count; a 12-bit camera stores counts x16, so the search believed the star had 16x more electrons than it did and chose apertures that were too small (measured on ASI183MM frames: 9.5 px instead of 16.5 px). It now uses the effective gain (EGAIN / ADU scale). Electron counts, SNR and the meter were already right.",
            "New: an Effective gain row under Gain and ADU scale shows electrons per stored pixel value (Gain / ADU scale) -- for an ASI183MM at gain 0, 3.62 / 16 = 0.226, the same number VariLab shows as its gain.",
            "New: Find Target takes proper motion from the target's own Gaia DR3 match, so stars VSX lists without proper motion are moved to where they are on the night. GJ 3470 (VSX, no proper motion) used to land 19 px from the star on a C11 + ASI183MM frame; it now lands 1 px away. Falls back to the catalogue's own proper motion when Gaia has no match, and the status line says which was used.",
            "New: Read noise (e-) field under Gain & Scaling, saved with each camera profile. Enter your camera's read noise at that gain (from the maker's chart); it is used when estimating ADU scale from the sky noise on calibrated frames, which matters most on short, dark-sky frames. Left blank, 2 e- is assumed and the source row says so. fluxlab-cli: --read-noise.",
            "New: Lock profile. Tick it under Camera Profiles and the selected saved profile's Gain, ADU scale and Full well stay in effect for every image you open, instead of each file's header (EGAIN) replacing them. The source rows show 'locked profile', the lock survives restarts, and fluxlab-cli gets the same thing as --lock-profile.",
            "New: on calibrated frames, where the x16 / x4 pixel pattern is gone, ADU scale is now estimated from the sky noise instead of being left unverified (shown as 'estimated from sky noise'). A calibrated frame saved as integers is no longer mistaken for a raw frame with scale 1.",
        }),

        new RevisionEntry("2.2.2", "2026-09-14", new[]
        {
            "Changed: the exposure meter now converges on a saturated star in one step instead of many. When the brightest pixel is clipped at the sensor's maximum, the true peak is unknown, so the app now bases an aggressive reduction on the total light collected (a lower bound on how far over-exposed you are) and flags the frame as SATURATED -- one shorter exposure clears it, and re-measuring that frame gives an exact suggestion. Previously it could only trim ~30% per attempt, so a badly over-exposed star took several tries.",
            "Changed: for a bright-but-not-clipped star (NEAR SATURATION), the suggested exposure is now scaled on the signal above the sky/bias floor rather than the raw peak, so the recommendation lands on target in a single step.",
            "New: opens tile-compressed FITS (.fz) files -- both integer (Rice/GZIP, the usual raw camera output) and float frames (Rice with subtractive-dither quantization, e.g. processed/calibrated frames). Decoded frames were verified pixel-for-pixel against astropy.",
            "New: colormaps. A dropdown in the toolbar (Gray, Viridis, Plasma, Inferno, Magma, Hot) maps brightness to colour, which can make faint structure easier to see. It is a display aid only -- it changes nothing about the pixel values or the photometry, and grayscale stays the default.",
            "New: the frame's Exposure time (from the FITS header) is shown in the Results panel, so you can relate the exposure meter's suggestion to the exposure that produced the frame.",
            "New: a What's New window on the first launch of each new version, listing that version's changes. Dismiss it once and it won't return until the next update.",
        }),

        new RevisionEntry("2.2.1", "2026-09-14", new[]
        {
            "Fixed: on a PC set to Windows Light mode, most button labels rendered as near-black text on FluxLab's dark panels and were almost unreadable. The app now always uses its own dark theme, regardless of the Windows light/dark setting.",
            "Fixed: a manually typed Full well could get stuck -- clearing the field left it blank rather than returning to the auto-derived value, and there was no way to un-set a manual value. Clearing the Full well field now immediately re-derives it for the current frame.",
            "Changed: a hand-typed Full well above the ADC-limited ceiling (physically unreachable at that gain and ADU scale, which would understate saturation) is now capped to the ceiling, with a note explaining why and how to reset. A value below the ceiling is a legitimate pixel-limited well and is kept as entered.",
            "Changed: the aperture and sky-annulus rings are thicker, recoloured (a bluer middle ring and a redder outer ring) and now pulse with a soft glow, so they are much easier to spot when the image is zoomed out.",
            "Changed: the exposure meter now flags TOO FAINT below a signal-to-noise of about 15 (was 10). AAVSO's CCD/CMOS photometry guidance calls SNR 10-20 'marginal' and below 10 'poor', so the warning now appears while you are still in the marginal band rather than only once the measurement is already poor.",
            "New: [?] help buttons in the Results panel explaining the Gain, ADU scale and Full well 'source' rows -- how each value is auto-detected from the header and pixel data but should be confirmed, and how binning changes ADU scale and full well. The User Guide's 'Gain, ADU scale, Full well & binning' section expands on all of it.",
            "Layout: a little more breathing room between the right-hand panel's controls and its scrollbar.",
        }),

        new RevisionEntry("2.2.0", "2026-09-12", new[]
        {
            "Renamed: the app is now FluxLab (was Simple FITS Viewer). Saved camera profiles are unaffected -- they still live in the same place and carry over automatically.",
            "New look: menu bar, header/logo banner, About, User Guide and Revision History now follow the shared visual style of the sibling apps (StarFix, VariLab, TransitLab) -- the Nord palette, the logo header, and a User Guide with a searchable body, a hyperlinked table of contents, and a back-to-top button.",
            "New: Plate Solve. A button solves the displayed frame in place by driving an installed StarFix headlessly, then fills in the WCS so the cursor RA/Dec, the WCS row and Find Target all work. StarFix is a directed solver, so it uses the frame's own RA/DEC header keywords as the hint, or the Find Target name when the header has none. FluxLab auto-detects a standard StarFix install (solver + Gaia catalog); Tools > Plate Solver allows a custom path and shows whether both are found.",
            "New: drag and drop. Drop FITS files or a folder anywhere on the window to open them -- one file opens on its own, several files or a dropped folder open as a steppable sequence, and non-FITS items are ignored.",
            "New: WCS support. A TAN plate solution in the header (with SIP distortion terms if present) is read and used. The cursor readout gains RA/Dec, Results gains the aperture's sky position and a \"WCS\" row naming the projection and plate scale. Validated against astropy over a 121-point grid on two real frames (one with SIP, one without), agreeing to 0.0002 mas. A header can carry BOTH a CD matrix and CDELT+PC and they can disagree (~3.3 px by the corners on one real frame); PC+CDELT takes precedence.",
            "New: Find Target. Type a name, press Find, and the aperture is placed on it -- looked up in AAVSO VSX, then the NASA Exoplanet Archive, then SIMBAD (by identifier alias). The name box pre-fills from the frame's OBJECT keyword. Requires a plate-solved frame.",
            "Find Target applies proper motion, per source. The three catalogues quote positions at different reference epochs (VSX and SIMBAD at J2000, the Exoplanet Archive at J2015.5 -- measured, not assumed). On a real 2026 frame, TOI-4479's uncorrected Exoplanet Archive position fell 6.75 px from the star, right at the edge of the centroid search where a slightly different offset biases the aperture centre invisibly; propagating to the frame's DATE-OBS brought it to 1.95 px. The status line reports the epoch used and how far the final lock sits from the catalogue position, flagging anything past 3\".",
        }),

        new RevisionEntry("2.1.0", "2026-09-11", new[]
        {
            "Changed: aperture auto-sizing now picks the radius that maximises SNR, walking the curve of growth outward, instead of scaling a measured FWHM by 1.5x. On a real frame the SNR optimum was r=9 (SNR 42.8) while 1.5xFWHM would have chosen r=17 -- twice the signal for worse precision (SNR 32.3). It also removes the old fixed fallback radius for faint stars.",
            "Changed: apertures now use fractional pixel overlap -- an edge pixel contributes the fraction of its area inside the circle, not an all-or-nothing pixel-centre test. Measured across 81 sub-pixel positions spanning +/-1 px of drift, flux scatter fell from 0.90% (9.8 mmag) to 0.64% (7.0 mmag). \"Aperture pixels\" is now the effective area and may show a fractional value.",
            "The SNR search stops once the target's own light runs out, rather than taking the best SNR over the whole range -- without that guard a nearby star entering the aperture raises SNR again further out (seen on a real MObs frame where it returned r=29.5 and measured a second star as part of the target).",
            "Fixed: when a file has no EGAIN keyword (MicroObservatory frames carry none), the Gain field keeps the previous value but now says \"carried over -- no EGAIN in this file\" instead of falsely claiming \"FITS header (EGAIN)\". A new \"Gain source\" row makes this visible.",
            "Fixed: saved camera profiles could vanish -- they were written next to the executable, tied to one build/install folder. They now live in %AppData%\\SimpleFitsViewer\\, and existing beside-the-exe profiles are migrated there automatically on first run.",
            "New: a \"Colour filter\" row reports whether the frame is a one-shot colour mosaic (e.g. \"OSC (RGGB) -- undebayered\") or mono. None of the photometry maths changes for a colour sensor, but an aperture on an undebayered mosaic sums R/G/G/B pixels of very different response (measured 32%/58%/10% of flux on a red star), so it is a blended bandpass rather than any standard filter.",
        }),

        new RevisionEntry("2.0.1", "2026-09-11", new[]
        {
            "Fixed: the Black/White level sliders were effectively unusable on real light frames -- they mapped across the full data range, which is set by a handful of saturated star cores. On a measured example the useful stretch window was only 0.57% of slider travel and one button press moved 653 ADU. Levels now map onto a robust display range (0.1-99.9 percentile, padded), so that window spans about half the slider and a button press moves ~7 ADU.",
            "Fixed: the histogram binned over the full data range too, piling nearly every pixel into the leftmost bin. It now shares the sliders' robust range, so histogram, level lines and image agree.",
            "Changed: Auto Stretch now uses ZScale (the IRAF/DS9 algorithm) instead of the 1st/99th-percentile stand-in the port shipped with. Limits are precomputed at load, so it is now instant.",
            "Fixed: FITS files whose image sits in an extension rather than the primary HDU would not open at all (blank window, no error) -- any file unpacked from .fz has this layout. The reader now walks the HDU chain; table extensions are skipped rather than misread as pixels.",
            "New: Full well is auto-derived on load instead of being a research-it-yourself field. The ceiling that governs saturation is min(physical capacity, ADC ceiling x Gain), and the second term follows from BITPIX, Gain and ADU scale. A \"Full well source\" row shows whether the value was derived or typed.",
            "User Guide: expanded the Gain & Scaling section to explain why Full well is a per-pixel gain-dependent limit while Target electrons is a whole-aperture total that is not capped by it, and why 100,000 is a reasonable default for any camera.",
        }),

        new RevisionEntry("2.0.0", "2026-08-05", new[]
        {
            "Full C# port of the Python v1.4.0 app, split into a shared FitsPhotometry.Core library (FITS reading, aperture photometry, exposure meter) and this Avalonia desktop app, so the same Core can later be referenced by a NINA plugin.",
            "Pan (middle-drag) and scroll-wheel zoom centered on the cursor.",
            "Histogram with Auto Stretch, draggable black/white lines, and +/- fine-adjustment buttons.",
            "Fixed a real bug where Total Electrons was silently overstated on calibrated/float FITS files, because the ADU-scale auto-detector only works on exact-integer data.",
            "Added a safeguard against noise-dominated FWHM measurements on faint stars, and a robust (MAD-based) background estimator that resists contamination from nearby bright stars.",
            "The sky annulus now verifies it has reached flat background and grows outward automatically, rather than trusting a fixed offset from the aperture radius.",
            "Manual control over the aperture/annulus set: type exact radii into the Geometry fields, or left-click-drag an existing set to move it without resizing.",
            "FITS header viewer/editor (Tools > FITS Header...): search, edit, add and delete header cards, then save back into the file in place -- pixel data is copied through byte-for-byte.",
            "Open Directory... loads a folder of FITS files as a steppable sequence: first/prev/play/next/last plus a seek slider. An existing aperture keeps its position and stretch across frames, only re-measuring each new frame.",
            "Named, savable camera profiles (Gain/ADU scale/Full well/Target electrons), in addition to automatic last-used persistence.",
        }),
    };
}
