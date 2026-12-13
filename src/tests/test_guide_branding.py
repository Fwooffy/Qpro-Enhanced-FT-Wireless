"""Check public branding, compatibility instructions and the rendered PDF.

Run against a review PDF before copying it into a release. File identities used
by old updaters deliberately retain their legacy names.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
from pathlib import Path

import pdfplumber
from pypdf import PdfReader


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("pdf", type=Path)
    parser.add_argument("--audit", type=Path, required=True)
    parser.add_argument("--version", help="Expected three-part version; defaults to the text guide's declared version")
    parser.add_argument("--pages", type=int, help="Expected pages; defaults to cover plus the print source's H2 sections")
    args = parser.parse_args()
    source = Path(__file__).resolve().parents[1]
    checks = []
    version_match = re.search(r"^# Qpro Companion (V\d+\.\d+\.\d+)",
                              (source / "RELEASE_INSTRUCTIONS.md").read_text(encoding="utf-8"))
    if version_match is None:
        raise ValueError("Text setup instructions must declare a three-part release version")
    version = args.version or version_match[1]
    if not re.fullmatch(r"V\d+\.\d+\.\d+", version):
        raise ValueError("Expected version must use Vmajor.minor.patch")
    expected_pages = args.pages if args.pages is not None else 1 + len(re.findall(
        r"^## ", (source / "PDF_GUIDE.md").read_text(encoding="utf-8"), re.MULTILINE))
    if expected_pages < 2:
        raise ValueError("Expected guide must include a cover and at least one content page")

    def check(name, passed):
        checks.append({"name": name, "passed": bool(passed)})

    reader = PdfReader(args.pdf)
    texts = [page.extract_text() or "" for page in reader.pages]
    flat = " ".join("\n".join(texts).split())
    check(f"Reviewed {expected_pages}-page source structure", len(reader.pages) == expected_pages)
    check("Public title metadata", reader.metadata.title == f"Qpro Companion {version} - Quick-start guide")
    check("Author credit", reader.metadata.author == "Fwooffy")
    check("Branded cover bookmark", reader.outline[0].title == "Qpro Companion")
    check("One bookmark per guide page", len(reader.outline) == len(reader.pages))
    check("No PDF JavaScript", "/JavaScript" not in str(reader.trailer["/Root"].get("/Names", {})))

    # The print guide is a quick start. Specialist instructions remain in the
    # linked text guides instead of requiring their implementation detail here.
    required = [f"QproCompanion.{version}.zip", "QproFaceTracking.exe",
                ".qptonguemodel", "Action Menu > OSC > Enabled", "9015",
                "First-time setup > Connect to VRChat", "Direct to VRChat",
                "Check VRChat connection", "Native face and eyes stream automatically",
                "native forwarding continues", "Close Companion to stop direct output",
                "First-time setup > Connect your Quest Pro", "Check USB connection",
                "Always allow from this computer", "Shell / ADB Shell",
                "First-time setup > Prepare extra tracking", "Install runtime",
                "Preview tracking cameras", "defaults off", "Activity > Tracking health",
                "Individual cheek puff", "Individual cheek suck", "Cheek adjustment details",
                "Tongue tracking (experimental)", "Boost both brows", "Left and right brow filters",
                "Custom expression filters", "Apply filter", "Controller setup",
                "Pose guide", "Tip visible", "Up and to your left", "Curl up, side view",
                "provided by Magisk", "stays off and disabled",
                "Skip Check gaze setup and Prepare gaze", "does not disable Magisk modules",
                "Eye smoothing", "0%", "GPU type for setup", "Settings >", "Continue",
                "No manually supplied engine file", "firmware support varies",
                "some CPU work remaining", "Automatically switch between controllers and hands",
                "Simultaneous Hands & Controllers", "Avatars Use Finger Tracking",
                "close SteamVR", "Check hand/controller compatibility",
                "startup still validates", "both hands", "confirmed cleanup",
                "Thumb-rest mode", "Apply mode to", "Swipe sensitivity",
                "Developer tongue model", "Mustachio", "highly experimental",
                "Quick refinement", "Full dataset", "your own sides",
                "same folder", "preserving personal models, recordings, options and connections",
                "V3.0.3 to V3.1.0", "Updates > Components", "Include prereleases (test builds)",
                "Optional VRCFaceTracking backup", "ModuleProcess", "Install Qpro backup module",
                "Check backup connection", "Launch with SteamVR", "SHARED_MEMORY_FAILED",
                "questpro-live-relay.txt", "Activity > Restore stock VRCFT",
                "Recover Qpro gaze", "Reset legacy gaze", "Copy diagnostics", "keep captures private"]
    for phrase in required:
        check("Required instruction: " + phrase, phrase in flat)

    for phrase in ["Capture and train", "Your session >", "Show connection and camera settings",
                   "Show hands setup and uninstall", "Experimental Touch Pro thumb-rest input",
                   "QPRO HUB", "Live tracking", "Camera cheek puff", "Calibrate cheek puff",
                   "Developer lower-face model", "v13", "37 cards", "79 cards", "21 cheek",
                   "qpro_touch_pro", "TOUCHPAD_WAITING", "Under Show hand and controller details, choose",
                   "Reconnect USB", "Show module uninstall", "Show camera settings",
                   "Install your VRCFaceTracking module", "3. VRCFT module",
                   "latest VRCFaceTracking from Steam", "Stream native face and eyes", "Stop ends Companion output",
                   "1. Connect", "2. PC runtime", "3. VRChat OSC", "Legacy recovery only",
                   "Show VRCFaceTracking module maintenance", "Uninstall Qpro module",
                   "Direct to VRChat (default)", "Return to direct output"]:
        check("No obsolete instruction: " + phrase, phrase not in flat)

    markdown = (source / "PDF_GUIDE.md").read_text(encoding="utf-8")
    for label in ("Open Facial tracking", "Next step"):
        check("No obsolete setup button: " + label, f"**{label}**" not in markdown)

    links = 0
    internal_targets, external_urls = [], set()
    page_refs = [page.indirect_reference for page in reader.pages]
    for index, page in enumerate(reader.pages, 1):
        text = texts[index - 1]
        check(f"Page {index}: public header", "QPRO COMPANION / QUICK-START GUIDE" in " ".join(text.split()))
        check(f"Page {index}: watermark and page count", "Made by Fwooffy" in text and f"{index:02d} / {expected_pages:02d}" in text)
        for pointer in page.get("/Annots", []):
            item = pointer.get_object()
            if item.get("/Subtype") != "/Link":
                continue
            links += 1
            action = item.get("/A", {})
            if action.get("/S") == "/URI":
                external_urls.add(str(action.get("/URI")))
            destination = item.get("/Dest")
            if destination is not None:
                if isinstance(destination, list) and destination:
                    internal_targets.append(destination[0])
                check(f"Page {index}: valid internal link {links}",
                      isinstance(destination, list) and bool(destination) and destination[0] in page_refs)
    models_page = next(page for page in reader.pages if "Improve tongue tracking" in page.extract_text())
    check("The pose strip contains all four examples", len(models_page.images) == 4)
    check("Quick start stays within eight pages", len(reader.pages) <= 8)
    check("Every content page has an internal navigation link",
          all(target in internal_targets for target in page_refs[1:]))
    for suffix in ("blob/main/src/RELEASE_INSTRUCTIONS.md", "blob/main/src/CONTROLLER_INPUT.md", "issues", "releases"):
        check("Detailed reference link: " + suffix,
              any(url.endswith("/" + suffix) for url in external_urls))

    with pdfplumber.open(args.pdf) as document:
        for index, page in enumerate(document.pages, 1):
            outside = [word["text"] for word in page.extract_words()
                       if word["x0"] < 47 or word["x1"] > page.width - 47
                       or word["top"] < 14 or word["bottom"] > page.height - 20]
            check(f"Page {index}: text within margins", not outside)

    names = ["README.md", "RELEASE_INSTRUCTIONS.md", "RELEASE_FIX_NOTES.md", "RELEASE_README.md",
             f"RELEASE_NOTES_{version}.md", "PDF_GUIDE.md", "CONTROLLER_INPUT.md"]
    for name in names:
        text = (source / name).read_text(encoding="utf-8")
        check(f"{name}: public title", text.splitlines()[0].startswith("# Qpro Companion"))
        check(f"{name}: current page labels", "Live tracking" not in text)
        check(f"{name}: no withdrawn controller identity", "qpro_touch_pro" not in text and "TOUCHPAD_WAITING" not in text)
        check(f"{name}: no trailing spaces", not any(line.rstrip() != line for line in text.splitlines()))
    for path in [source.parent / "README.md", source / "RELEASE_INSTRUCTIONS.md", source / "RELEASE_README.md"]:
        text = path.read_text(encoding="utf-8")
        check(f"{path.name}: manual launch kept accurate", "QproFaceTracking.exe" in text)
        if path == source.parent / "README.md":
            check("Published README: latest public release", "/releases/latest)" in text)
            check("Published README: legacy identities explained", "existing app/data folders" in text and "update compatibility" in text)
        else:
            document_version = re.search(r"^# Qpro Companion (V\d+\.\d+\.\d+)", text)[1]
            check(f"{path.name}: both download aliases explained", f"QproCompanion.{document_version}.zip" in text and f"QproFaceTracking.{document_version}.zip" in text)
        check(f"{path.name}: model export preserved", ".qptonguemodel" in text)

    result = {"status": "PASS" if all(item["passed"] for item in checks) else "FAIL",
              "pdf": str(args.pdf), "sha256": hashlib.sha256(args.pdf.read_bytes()).hexdigest(),
              "pages": len(reader.pages), "bytes": args.pdf.stat().st_size, "links": links, "checks": checks}
    args.audit.parent.mkdir(parents=True, exist_ok=True)
    args.audit.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(f"{result['status']}: {sum(item['passed'] for item in checks)}/{len(checks)} checks; {len(reader.pages)} pages")
    for item in checks:
        if not item["passed"]:
            print("FAIL: " + item["name"])
    return 0 if result["status"] == "PASS" else 1


if __name__ == "__main__":
    raise SystemExit(main())
