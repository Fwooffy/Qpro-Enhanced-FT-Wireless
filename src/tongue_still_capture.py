#!/usr/bin/env python3
"""User-paced, exact-frame stereo tongue dataset capture."""

from __future__ import annotations

import hashlib
import json
import time
from dataclasses import asdict, dataclass, field
from pathlib import Path

import cv2
import numpy as np

from capture_format import CaptureWriter


# OpenCV uses BGR. These colors match the standard Qpro Companion theme.
BACKGROUND = (33, 29, 22)
PANEL = (46, 41, 31)
INSET = (38, 33, 23)
RAISED = (62, 56, 43)
BORDER = (110, 103, 83)
ACCENT = (198, 208, 114)
TEXT = (255, 255, 255)
MUTED = (201, 197, 180)
GOOD = (184, 228, 145)
WARNING = (138, 208, 240)
CALIBRATION_WIDTH, CALIBRATION_HEIGHT = 1280, 800
CAMERA_X, CAMERA_Y, CAMERA_SIZE = (48, 370), 234, 306


def _text(image, value, x, y, size=0.6, color=TEXT, weight=1, *, max_width=None):
    if max_width is not None:
        # OpenCV 4 and 5 ship different font metrics.
        width = _text_width(value, size, weight)
        if width > max_width:
            size *= (max_width - 2) / width
    cv2.putText(image, value, (x, y), cv2.FONT_HERSHEY_SIMPLEX,
                size, color, weight, cv2.LINE_AA)


def _text_width(value: str, size: float, weight: int = 1) -> int:
    return cv2.getTextSize(value, cv2.FONT_HERSHEY_SIMPLEX, size, weight)[0][0]


def _right_text(image, value, right, y, size, color=MUTED, weight=1):
    _text(image, value, right - _text_width(value, size, weight), y, size, color, weight)


def _instruction_lines(instruction: str, width: int, size: float) -> list[str]:
    """Balance the two lines of longer prompts, preferring full sentences."""
    if _text_width(instruction, size) <= width:
        return [instruction]
    words = instruction.split()
    splits = [(" ".join(words[:i]), " ".join(words[i:])) for i in range(1, len(words))]

    def score(pair):
        longest = max(_text_width(line, size) for line in pair)
        return longest > width, not pair[0].endswith("."), longest

    return list(min(splits, key=score)) if splits else [instruction]


@dataclass(frozen=True)
class TongueStillPrompt:
    name: str
    instruction: str
    targets: dict[str, float] = field(default_factory=dict)
    context: str = "relaxed jaw"
    guide: str = "Tongue fully hidden"
    recommended_captures: int = 6
    minimum_captures: int = 4


def pose_example_key(value: TongueStillPrompt) -> str:
    # Include the context and targets so cards with the same title can have
    # different renders. Wording and recommended still counts can change freely.
    identity = json.dumps([value.name, value.context, sorted(value.targets.items())],
                          ensure_ascii=True, separators=(",", ":"))
    return hashlib.sha256(identity.encode("ascii")).hexdigest()[:24]


def prompt(
    name: str,
    instruction: str,
    targets: dict[str, float] | None = None,
    *,
    context: str = "relaxed jaw",
    guide: str = "Tongue fully hidden",
    captures: int = 6,
) -> TongueStillPrompt:
    return TongueStillPrompt(
        name=name,
        instruction=instruction,
        targets=targets or {},
        context=context,
        guide=guide,
        recommended_captures=captures,
        minimum_captures=max(3, captures - 2),
    )


def visible(**targets: float) -> dict[str, float]:
    return {"visibility": 1.0, **targets}


# Definitions follow VRCFT Unified Expressions. Horizontal is wearer-relative:
# positive/right and negative/left. Vertical is positive/up and negative/down.
TONGUE_STILL_PROMPTS = [
    # Hard negatives are deliberately varied. They teach visibility separately
    # from jaw, lips, teeth, cheeks, and ordinary speech.
    prompt("Neutral, lips closed", "Relax your whole lower face; keep the tongue fully inside."),
    prompt("Neutral, lips parted", "Part your lips slightly while the tongue stays behind the teeth.", context="lips slightly parted"),
    prompt("Smile, lips closed", "Hold a broad closed-mouth smile; tongue fully hidden.", context="closed-mouth smile"),
    prompt("Smile, teeth visible", "Show your teeth in a broad smile; tongue stays behind them.", context="smile + teeth"),
    prompt("Jaw half open", "Open your jaw halfway with the tongue resting inside.", context="jaw half open"),
    prompt("Jaw fully open", "Open as wide as comfortable without showing your tongue.", context="jaw wide"),
    prompt("Pucker", "Pucker your lips firmly; tongue stays inside.", context="pucker"),
    prompt("Funnel / O", "Make a large rounded O shape; tongue remains hidden.", context="rounded lips"),
    prompt("Pressed lips", "Press both lips together firmly; tongue stays inside.", context="lip press"),
    prompt("Mouth left", "Pull your mouth toward your left; tongue hidden.", context="asymmetric mouth"),
    prompt("Mouth right", "Pull your mouth toward your right; tongue hidden.", context="asymmetric mouth"),
    prompt("Cheeks puffed", "Puff both cheeks while keeping the tongue hidden.", context="cheek puff"),
    prompt("Cheeks sucked", "Suck both cheeks inward while keeping the tongue hidden.", context="cheek suck"),
    prompt("Teeth / lower lip down", "Expose the lower teeth by pulling the lower lip down; tongue hidden.", context="teeth visible"),
    prompt("Speech: EE", "Hold an EE mouth shape; tongue stays inside.", context="speech / teeth"),
    prompt("Speech: AH", "Hold an AH mouth shape; tongue stays inside.", context="speech / open jaw"),
    prompt("Speech: OH", "Hold an OH mouth shape; tongue stays inside.", context="speech / rounded lips"),

    # Extension strength is explicit rather than inferred from a delayed meter.
    prompt("Tongue tip visible (25%)", "Show only the very tip. Hold completely still for each capture.",
           visible(extension=0.25), guide="TongueOut 0.25", captures=8),
    prompt("Tongue halfway out (50%)", "Extend straight forward to about half of your comfortable maximum.",
           visible(extension=0.50), guide="TongueOut 0.50", captures=8),
    prompt("Tongue mostly out (75%)", "Extend straight forward to about three quarters of maximum.",
           visible(extension=0.75), guide="TongueOut 0.75", captures=8),
    prompt("Tongue fully out (100%)", "Extend straight forward as far as is comfortable.",
           visible(extension=1.0), guide="TongueOut 1.00", captures=8),
    prompt("Tongue out, lips closed around it", "Gently close your lips around a fully extended tongue.",
           visible(extension=1.0), context="closed lips", guide="TongueOut 1.00", captures=8),
    prompt("Tongue out, teeth visible", "Show your teeth while holding the tongue fully extended.",
           visible(extension=1.0), context="teeth visible", guide="TongueOut 1.00", captures=8),
    prompt("Tongue out, jaw wide", "Open wide and hold the tongue fully extended.",
           visible(extension=1.0), context="jaw wide", guide="TongueOut 1.00", captures=8),
    prompt("Tongue out while smiling", "Smile broadly while holding the tongue fully extended.",
           visible(extension=1.0), context="smile", guide="TongueOut 1.00", captures=8),

    # Cardinal and diagonal pointing. Capture moderate and full variants so the
    # signed axes can interpolate rather than only seeing endpoints.
    prompt("Tongue left (50%)", "Point the visible tip halfway toward your left.",
           visible(extension=0.75, horizontal=-0.5), guide="TongueLeft 0.50"),
    prompt("Tongue left (100%)", "Point the visible tip as far toward your left as comfortable.",
           visible(extension=0.75, horizontal=-1.0), guide="TongueLeft 1.00"),
    prompt("Tongue right (50%)", "Point the visible tip halfway toward your right.",
           visible(extension=0.75, horizontal=0.5), guide="TongueRight 0.50"),
    prompt("Tongue right (100%)", "Point the visible tip as far toward your right as comfortable.",
           visible(extension=0.75, horizontal=1.0), guide="TongueRight 1.00"),
    prompt("Tongue up (50%)", "Point the visible tip halfway upward.",
           visible(extension=0.75, vertical=0.5), guide="TongueUp 0.50"),
    prompt("Tongue up (100%)", "Point the visible tip as far upward as comfortable.",
           visible(extension=0.75, vertical=1.0), guide="TongueUp 1.00"),
    prompt("Tongue down (50%)", "Point the visible tip halfway downward.",
           visible(extension=0.75, vertical=-0.5), guide="TongueDown 0.50"),
    prompt("Tongue down (100%)", "Point the visible tip as far downward as comfortable.",
           visible(extension=0.75, vertical=-1.0), guide="TongueDown 1.00"),
    prompt("Tongue upper-left", "Point diagonally up and toward your left.",
           visible(extension=0.75, horizontal=-1.0, vertical=1.0), guide="Up + Left"),
    prompt("Tongue upper-right", "Point diagonally up and toward your right.",
           visible(extension=0.75, horizontal=1.0, vertical=1.0), guide="Up + Right"),
    prompt("Tongue lower-left", "Point diagonally down and toward your left.",
           visible(extension=0.75, horizontal=-1.0, vertical=-1.0), guide="Down + Left"),
    prompt("Tongue lower-right", "Point diagonally down and toward your right.",
           visible(extension=0.75, horizontal=1.0, vertical=-1.0), guide="Down + Right"),

    # Fixed intermediate positions reveal whether the model can resolve X and
    # Y together. A sweep would give every captured frame the same label even
    # though the tip moves, so each card asks for one held pose.
    prompt("Tongue upper-left (half diagonal)", "Hold the visible tip halfway up and halfway toward your left.",
           visible(extension=0.75, horizontal=-0.5, vertical=0.5), guide="Up 0.50 + Left 0.50"),
    prompt("Tongue upper-right (half diagonal)", "Hold the visible tip halfway up and halfway toward your right.",
           visible(extension=0.75, horizontal=0.5, vertical=0.5), guide="Up 0.50 + Right 0.50"),
    prompt("Tongue lower-left (half diagonal)", "Hold the visible tip halfway down and halfway toward your left.",
           visible(extension=0.75, horizontal=-0.5, vertical=-0.5), guide="Down 0.50 + Left 0.50"),
    prompt("Tongue lower-right (half diagonal)", "Hold the visible tip halfway down and halfway toward your right.",
           visible(extension=0.75, horizontal=0.5, vertical=-0.5), guide="Down 0.50 + Right 0.50"),
    prompt("Tongue fully up, half left", "Hold the tip fully upward and halfway toward your left, visible in both views.",
           visible(extension=0.75, horizontal=-0.5, vertical=1.0), guide="Up 1.00 + Left 0.50"),
    prompt("Tongue fully up, half right", "Hold the tip fully upward and halfway toward your right, visible in both views.",
           visible(extension=0.75, horizontal=0.5, vertical=1.0), guide="Up 1.00 + Right 0.50"),
    prompt("Tongue fully down, half left", "Hold the tip fully downward and halfway toward your left, visible in both views.",
           visible(extension=0.75, horizontal=-0.5, vertical=-1.0), guide="Down 1.00 + Left 0.50"),
    prompt("Tongue fully down, half right", "Hold the tip fully downward and halfway toward your right, visible in both views.",
           visible(extension=0.75, horizontal=0.5, vertical=-1.0), guide="Down 1.00 + Right 0.50"),
    prompt("Tongue far left, half up", "Hold the tip far toward your left and halfway upward, visible in both views.",
           visible(extension=0.75, horizontal=-1.0, vertical=0.5), guide="Left 1.00 + Up 0.50"),
    prompt("Tongue far right, half up", "Hold the tip far toward your right and halfway upward, visible in both views.",
           visible(extension=0.75, horizontal=1.0, vertical=0.5), guide="Right 1.00 + Up 0.50"),
    prompt("Tongue far left, half down", "Hold the tip far toward your left and halfway downward, visible in both views.",
           visible(extension=0.75, horizontal=-1.0, vertical=-0.5), guide="Left 1.00 + Down 0.50"),
    prompt("Tongue far right, half down", "Hold the tip far toward your right and halfway downward, visible in both views.",
           visible(extension=0.75, horizontal=1.0, vertical=-0.5), guide="Right 1.00 + Down 0.50"),

    # The visible tip is hardest to distinguish when extension is small or
    # lips, teeth, and fit change. Match these conditions to hidden cards above.
    prompt("Tongue tip with smile and teeth", "Show only a clearly visible centered tip while smiling with teeth visible.",
           visible(extension=0.25), context="smile + teeth", guide="TongueOut 0.25", captures=8),
    prompt("Tongue tip with jaw half open", "Keep the jaw halfway open and show only a clearly visible centered tip.",
           visible(extension=0.25), context="jaw half open", guide="TongueOut 0.25", captures=8),
    prompt("Tongue tip with rounded lips", "Make a comfortable rounded mouth while showing a centered tip in both camera views.",
           visible(extension=0.25), context="rounded lips", guide="TongueOut 0.25", captures=8),
    prompt("Small headset-fit change, tongue hidden", "Make a small comfortable headset-fit adjustment between stills; keep the tongue hidden.",
           context="fit variation"),
    prompt("Small headset-fit change, tongue visible", "Repeat small comfortable fit adjustments with the tongue centered and clearly visible in both views.",
           visible(extension=0.75), context="fit variation", guide="TongueOut 0.75"),

    # Keep the two tip-curvature poses that remain visible from the lower
    # cameras. Roll/squish/flat/twist were removed: the Quest Pro views do not
    # expose those shapes consistently enough for honest supervision.
    prompt("Bend tongue downward", "Arch the tongue upward and then bend the tip downward.",
           visible(extension=0.75, bend_down=1.0), guide="TongueBendDown 1.00"),
    prompt("Curl tongue upward", "Arch the tongue downward and then curl the tip upward.",
           visible(extension=0.75, curl_up=1.0), guide="TongueCurlUp 1.00"),

    # A small, balanced clothing pair teaches that an edge entering the camera
    # is not itself a tongue, without dominating the full curriculum.
    prompt("Clothing edge, tongue hidden", "Let a shirt or collar edge barely enter the bottom of the views. Keep the tongue fully hidden.", context="environment hard negative"),
    prompt("Clothing edge, tongue visible", "Keep the same shirt or collar edge barely visible while extending the tongue straight forward.", visible(extension=0.75), context="matched environment positive", guide="TongueOut 0.75"),
]


# A compact follow-up set for real-world mistakes discovered after the broad
# calibration. It deliberately pairs nuisance conditions with matching visible
# tongue poses so the network cannot learn that a shifted headset or shirt edge
# always means "hidden".
TONGUE_CORRECTION_PROMPTS = [
    prompt("Slight smile, tongue hidden", "Hold the exact small smile that caused false positives. Keep the tongue fully inside; vary smile strength slightly between captures.", context="targeted slight-smile negative", captures=10),
    prompt("Slight smile, lips parted", "Smile gently with lips just parted and tongue behind the teeth. Vary the opening slightly.", context="targeted smile negative", captures=10),
    prompt("Smile transition, tongue hidden", "Capture several different points between neutral and a broad smile. The tongue must remain hidden for every still.", context="variable smile negative", captures=10),
    prompt("Shirt edge barely visible", "Keep a neutral mouth and deliberately reproduce the shirt edge entering the bottom of either camera. Vary how much is visible.", context="environment hard negative", captures=12),
    prompt("Shirt edge plus slight smile", "Keep the tongue hidden while combining the troublesome shirt edge with a small smile.", context="environment + smile negative", captures=10),
    prompt("Shirt edge plus open jaw", "Let the shirt edge enter view while opening the jaw to several comfortable amounts. Tongue stays hidden.", context="environment + jaw negative", captures=8),
    prompt("Headset shifted upward", "Move the headset slightly higher than normal; sample neutral, parted, and slight-smile mouths with tongue hidden.", context="fit-shift negative", captures=8),
    prompt("Headset shifted downward", "Move the headset slightly lower than normal; sample neutral, parted, and slight-smile mouths with tongue hidden.", context="fit-shift negative", captures=8),
    prompt("Headset shifted left/right", "Shift the headset a little left and right between captures. Keep the tongue hidden and include a few small smiles.", context="fit-shift negative", captures=10),
    prompt("Chin tucked, tongue hidden", "Tuck your chin so clothing approaches the camera view. Vary jaw opening and keep the tongue fully hidden.", context="pose/environment negative", captures=10),
    prompt("Speech and lip motion", "Capture varied EE, AH, OH, pucker, and lip-press shapes. Tongue remains hidden in every still.", context="mixed expression negative", captures=12),

    prompt("Tongue tip with slight smile", "Show only the tongue tip while holding a small smile. Include small natural fit variations.", visible(extension=0.25), context="matched smile positive", guide="TongueOut 0.25", captures=10),
    prompt("Tongue fully out with slight smile", "Hold a small smile with the tongue fully extended.", visible(extension=1.0), context="matched smile positive", guide="TongueOut 1.00", captures=10),
    prompt("Tongue tip with shirt visible", "Show only the tongue tip while deliberately keeping the shirt edge barely in view.", visible(extension=0.25), context="matched environment positive", guide="TongueOut 0.25", captures=10),
    prompt("Tongue out with shirt visible", "Keep the shirt edge in view while holding the tongue straight forward at roughly 75% extension.", visible(extension=0.75), context="matched environment positive", guide="TongueOut 0.75", captures=12),
    prompt("Tongue out, shifted headset", "Extend straight forward while repeating small up/down/left/right headset-fit shifts between captures.", visible(extension=0.75), context="matched fit-shift positive", guide="TongueOut 0.75", captures=12),

    prompt("Direction left (75%)", "Hold the visible tip at roughly three-quarters of your comfortable wearer-left range for every capture.", visible(extension=0.75, horizontal=-0.75), guide="TongueLeft 0.75", captures=12),
    prompt("Direction right (75%)", "Hold the visible tip at roughly three-quarters of your comfortable wearer-right range for every capture.", visible(extension=0.75, horizontal=0.75), guide="TongueRight 0.75", captures=12),
    prompt("Direction up (75%)", "Hold the visible tip at roughly three-quarters of your comfortable upward range for every capture.", visible(extension=0.75, vertical=0.75), guide="TongueUp 0.75", captures=12),
    prompt("Direction down (75%)", "Hold the visible tip at roughly three-quarters of your comfortable downward range for every capture.", visible(extension=0.75, vertical=-0.75), guide="TongueDown 0.75", captures=12),
    prompt("Direction upper-left (75%)", "Hold a fixed three-quarter diagonal upper-left pose for every capture.", visible(extension=0.75, horizontal=-0.75, vertical=0.75), guide="Up + Left 0.75", captures=10),
    prompt("Direction upper-right (75%)", "Hold a fixed three-quarter diagonal upper-right pose for every capture.", visible(extension=0.75, horizontal=0.75, vertical=0.75), guide="Up + Right 0.75", captures=10),
    prompt("Direction lower-left (75%)", "Hold a fixed three-quarter diagonal lower-left pose for every capture.", visible(extension=0.75, horizontal=-0.75, vertical=-0.75), guide="Down + Left 0.75", captures=10),
    prompt("Direction lower-right (75%)", "Hold a fixed three-quarter diagonal lower-right pose for every capture.", visible(extension=0.75, horizontal=0.75, vertical=-0.75), guide="Down + Right 0.75", captures=10),
]


# A wearer-friendly quick refinement. Every card needs at most six intentional
# stills and concentrates on the outputs the lower cameras can actually see.
# The broad full dataset remains available for uncommon expressions and fit.
TONGUE_REFINEMENT_PROMPTS = [
    prompt("Neutral and natural mouth", "Capture relaxed, slightly parted, and small-smile poses. Keep the tongue fully hidden in every still.", context="ordinary mouth negatives", captures=6),
    prompt("Jaw motion, tongue hidden", "Hold a few comfortable jaw openings with lips closed or parted. Keep the tongue behind the teeth.", context="jaw-motion negatives", captures=6),
    prompt("Open mouth, tongue hidden", "Open your mouth comfortably and show teeth if desired, but keep the tongue fully inside.", context="open-mouth negatives", captures=6),
    prompt("Smile and teeth, tongue hidden", "Smile naturally, then show your teeth in some captures while keeping the tongue fully hidden.", context="smile and teeth hard negatives", captures=6),

    prompt("Straight tongue, 25%", "Show only the centered tip with no intentional up/down or left/right component.", visible(extension=0.25), context="neutral-axis anchor", guide="TongueOut 0.25; X/Y zero", captures=6),
    prompt("Straight tongue, 50%", "Extend halfway straight ahead with the tip centered vertically and horizontally.", visible(extension=0.50), context="neutral-axis anchor", guide="TongueOut 0.50; X/Y zero", captures=6),
    prompt("Straight tongue, 100%", "Extend straight ahead as far as is comfortable while keeping the tip centered.", visible(extension=1.0), context="neutral-axis anchor", guide="TongueOut 1.00; X/Y zero", captures=6),
    prompt("Tongue tip with smile", "Keep a small smile while showing only the tongue tip. Hold each pose before pressing Space.", visible(extension=0.25), context="matched smile positive", guide="TongueOut 0.25", captures=6),
    prompt("Tongue left", "Point the visible tip firmly toward your left and hold it still.", visible(extension=0.75, horizontal=-0.85), guide="TongueLeft 0.85", captures=6),
    prompt("Tongue right", "Point the visible tip firmly toward your right and hold it still.", visible(extension=0.75, horizontal=0.85), guide="TongueRight 0.85", captures=6),
    prompt("Tongue up", "Point the visible tip firmly upward and hold it still.", visible(extension=0.75, vertical=0.85), guide="TongueUp 0.85", captures=6),
    prompt("Tongue down", "Point the visible tip firmly downward and hold it still.", visible(extension=0.75, vertical=-0.85), guide="TongueDown 0.85", captures=6),
    prompt("Tongue upper-left", "Point diagonally up and toward your left. Use a comfortable jaw opening.", visible(extension=0.75, horizontal=-0.75, vertical=0.75), guide="Up + Left 0.75", captures=6),
    prompt("Tongue upper-right", "Point diagonally up and toward your right. Use a comfortable jaw opening.", visible(extension=0.75, horizontal=0.75, vertical=0.75), guide="Up + Right 0.75", captures=6),
    prompt("Tongue lower-left", "Point diagonally down and toward your left. Use a comfortable jaw opening.", visible(extension=0.75, horizontal=-0.75, vertical=-0.75), guide="Down + Left 0.75", captures=6),
    prompt("Tongue lower-right", "Point diagonally down and toward your right. Use a comfortable jaw opening.", visible(extension=0.75, horizontal=0.75, vertical=-0.75), guide="Down + Right 0.75", captures=6),
]


# A focused follow-up for mixed-axis errors and lower-face occlusion. The first
# ten cards retain the original extreme arc targets. Moderate corners provide
# another fixed point on both axes, rather than an ambiguously labeled sweep.
# Facial-hair cards pair each hidden pose with a visible pose under the same
# jaw/fit condition. On visible cards, adjust fit safely and retake any still
# where hair obscures the tip in either camera panel.
TONGUE_ARC_PROMPTS = [
    prompt("Fully up, far left", "Point fully upward and as far toward your left as comfortable. Hold the fixed pose before each capture.", visible(extension=0.75, horizontal=-1.0, vertical=1.0), guide="Up 1.00 + Left 1.00", captures=6),
    prompt("Fully up, half left", "Point fully upward while moving only halfway toward your left. This is up 100%, left 50%.", visible(extension=0.75, horizontal=-0.5, vertical=1.0), guide="Up 1.00 + Left 0.50", captures=6),
    prompt("Fully up, centered", "Point fully upward with no intentional left or right component.", visible(extension=0.75, horizontal=0.0, vertical=1.0), guide="Up 1.00; X zero", captures=6),
    prompt("Fully up, half right", "Point fully upward while moving only halfway toward your right. This is up 100%, right 50%.", visible(extension=0.75, horizontal=0.5, vertical=1.0), guide="Up 1.00 + Right 0.50", captures=6),
    prompt("Fully up, far right", "Point fully upward and as far toward your right as comfortable. Hold the fixed pose before each capture.", visible(extension=0.75, horizontal=1.0, vertical=1.0), guide="Up 1.00 + Right 1.00", captures=6),
    prompt("Fully down, far left", "Point fully downward and as far toward your left as comfortable. Hold the fixed pose before each capture.", visible(extension=0.75, horizontal=-1.0, vertical=-1.0), guide="Down 1.00 + Left 1.00", captures=6),
    prompt("Fully down, half left", "Point fully downward while moving only halfway toward your left. This is down 100%, left 50%.", visible(extension=0.75, horizontal=-0.5, vertical=-1.0), guide="Down 1.00 + Left 0.50", captures=6),
    prompt("Fully down, centered", "Point fully downward with no intentional left or right component.", visible(extension=0.75, horizontal=0.0, vertical=-1.0), guide="Down 1.00; X zero", captures=6),
    prompt("Fully down, half right", "Point fully downward while moving only halfway toward your right. This is down 100%, right 50%.", visible(extension=0.75, horizontal=0.5, vertical=-1.0), guide="Down 1.00 + Right 0.50", captures=6),
    prompt("Fully down, far right", "Point fully downward and as far toward your right as comfortable. Hold the fixed pose before each capture.", visible(extension=0.75, horizontal=1.0, vertical=-1.0), guide="Down 1.00 + Right 1.00", captures=6),

    prompt("Mid diagonal upper-left", "Hold the tip halfway up and halfway toward your left; keep the tongue visible in both panels.", visible(extension=0.75, horizontal=-0.5, vertical=0.5), guide="Up 0.50 + Left 0.50", captures=6),
    prompt("Mid diagonal upper-right", "Hold the tip halfway up and halfway toward your right; keep the tongue visible in both panels.", visible(extension=0.75, horizontal=0.5, vertical=0.5), guide="Up 0.50 + Right 0.50", captures=6),
    prompt("Mid diagonal lower-left", "Hold the tip halfway down and halfway toward your left; keep the tongue visible in both panels.", visible(extension=0.75, horizontal=-0.5, vertical=-0.5), guide="Down 0.50 + Left 0.50", captures=6),
    prompt("Mid diagonal lower-right", "Hold the tip halfway down and halfway toward your right; keep the tongue visible in both panels.", visible(extension=0.75, horizontal=0.5, vertical=-0.5), guide="Down 0.50 + Right 0.50", captures=6),

    prompt("Facial hair, neutral, tongue hidden", "Relax your mouth with facial hair in its normal position. Keep the tongue behind the teeth; vary the lips slightly.", context="facial hair / neutral", captures=6),
    prompt("Facial hair, neutral, tongue tip", "Keep the same relaxed jaw and hair position. Show only the centered tip, clearly visible in both panels.", visible(extension=0.25), context="facial hair / neutral", guide="TongueOut 0.25; X/Y zero", captures=6),
    prompt("Facial hair, smile, tongue hidden", "Smile slightly and vary the lip opening. Keep the tongue fully inside despite any moustache or beard shadow.", context="facial hair / smile", captures=6),
    prompt("Facial hair, smile, tongue tip", "Use the same slight smile and lip opening while showing the centered tongue tip in both panels.", visible(extension=0.25), context="facial hair / smile", guide="TongueOut 0.25; X/Y zero", captures=6),
    prompt("Facial hair, open jaw, tongue hidden", "Open the jaw comfortably at a few strengths. Keep the tongue behind the teeth while hair and chin remain in view.", context="facial hair / open jaw", captures=6),
    prompt("Facial hair, open jaw, tongue out", "Use the same comfortable jaw opening and extend the tongue straight forward, visible in both panels.", visible(extension=0.75), context="facial hair / open jaw", guide="TongueOut 0.75; X/Y zero", captures=6),
    prompt("Facial hair, fit variation, tongue hidden", "Make only small safe headset-fit changes between stills. Keep the tongue hidden and hair naturally in view.", context="facial hair / fit variation", captures=6),
    prompt("Facial hair, fit variation, tongue out", "Repeat those small headset-fit changes with the tongue centered and visible in both panels. If hair hides the tip, adjust fit safely and retake the still.", visible(extension=0.75), context="facial hair / fit variation", guide="TongueOut 0.75; X/Y zero", captures=6),
]


class TongueStillCaptureSession:
    """Captures only requested frames and journals every decision immediately."""

    def __init__(
        self,
        path: str | Path,
        *,
        prompts: list[TongueStillPrompt] | None = None,
        session_type: str = "tongue-stereo-stills-v1",
        title: str = "Full tongue calibration",
        example_directory: str | Path | None = None,
    ) -> None:
        self.path = Path(path).resolve()
        self.prompts = list(prompts or TONGUE_STILL_PROMPTS)
        self.session_type = session_type
        self.title = title
        self.current_index = 0
        self.pending_capture = False
        self.completed = False
        self.started_monotonic_ns = time.monotonic_ns()
        self.started_wall_ns = time.time_ns()
        self.finished_monotonic_ns: int | None = None
        self.samples: list[dict[str, object]] = []
        self.skipped_prompts: set[int] = set()
        self.message = ""
        self._example_directory = (
            Path(example_directory) if example_directory is not None
            else Path(__file__).resolve().with_name("calibration-poses")
        )
        self._examples: dict[str, str] | None = None
        self._example_checksums: dict[str, str] | None = None
        self._example_metadata: dict[str, dict] = {}
        self._example_view = "front"
        self._example_index = -1
        self._example: np.ndarray | None = None
        self._view_state: tuple | None = None
        self._view: np.ndarray | None = None
        self._save()

    @property
    def current(self) -> TongueStillPrompt:
        return self.prompts[self.current_index]

    def active_samples(self, prompt_index: int | None = None) -> list[dict[str, object]]:
        index = self.current_index if prompt_index is None else prompt_index
        return [
            sample for sample in self.samples
            if int(sample["promptIndex"]) == index and not sample.get("excluded", False)
        ]

    def handle_key(self, key: str) -> str | None:
        # A receiver poll can deliver extra keys after the final Enter or K.
        if self.completed:
            return None
        normalized = key.lower()
        if normalized == " ":
            if self.pending_capture:
                self.message = "A still is already queued. Keep holding the pose."
                return "not_ready"
            self.pending_capture = True
            self.message = "Waiting for the next frame from both cameras."
            return "started"
        if normalized in ("\r", "\n"):
            count = len(self.active_samples())
            if count < self.current.minimum_captures:
                remaining = self.current.minimum_captures - count
                self.message = f"Save {remaining} more {'still' if remaining == 1 else 'stills'} to continue."
                return "not_ready"
            self.skipped_prompts.discard(self.current_index)
            self.current_index += 1
            self.pending_capture = False
            if self.current_index >= len(self.prompts):
                self.current_index = len(self.prompts) - 1
                self.completed = True
                self.message = "Dataset capture complete."
                self._save()
                return "completed"
            self.message = ""
            self._save()
            return "advanced"
        if normalized == "k":
            self.skipped_prompts.add(self.current_index)
            self.current_index += 1
            self.pending_capture = False
            if self.current_index >= len(self.prompts):
                self.current_index = len(self.prompts) - 1
                self.completed = True
                self._save()
                return "completed"
            self.message = "Previous pose skipped."
            self._save()
            return "skipped"
        if normalized in ("b", "\x08"):
            self.current_index = max(0, self.current_index - 1)
            self.pending_capture = False
            self.message = "Your previous stills are kept."
            self._save()
            return "back"
        if normalized == "x":
            for sample in reversed(self.samples):
                if (int(sample["promptIndex"]) == self.current_index
                        and not sample.get("excluded", False)):
                    sample["excluded"] = True
                    self.message = "Last still excluded. You can take another."
                    self._save()
                    return "back"
            self.message = "No stills to undo for this pose."
            return "not_ready"
        return None

    def consume_frame(
        self,
        writer: CaptureWriter,
        transport_header: bytes,
        payload: bytes | memoryview,
        pc_monotonic_ns: int,
        pc_wall_ns: int,
    ) -> bool:
        if not self.pending_capture or self.completed:
            return False
        frame_index = writer.frame_count
        writer.write(transport_header, payload, pc_monotonic_ns, pc_wall_ns)
        prompt_value = self.current
        self.samples.append(
            {
                "frameIndex": frame_index,
                "promptIndex": self.current_index,
                "promptName": prompt_value.name,
                "targets": dict(prompt_value.targets),
                "context": prompt_value.context,
                "pcMonotonicNs": pc_monotonic_ns,
                "pcWallNs": pc_wall_ns,
                "excluded": False,
            }
        )
        self.pending_capture = False
        self.message = ""
        self._save()
        return True

    def finish(self, completed: bool | None = None) -> None:
        self.finished_monotonic_ns = time.monotonic_ns()
        if completed is not None:
            self.completed = completed
        self._save()

    def _save(self) -> None:
        payload = {
            "version": 1,
            "sessionType": self.session_type,
            "completed": self.completed,
            "startedMonotonicNs": self.started_monotonic_ns,
            "startedWallNs": self.started_wall_ns,
            "finishedMonotonicNs": self.finished_monotonic_ns,
            "currentPrompt": self.current_index,
            "skippedPrompts": sorted(self.skipped_prompts),
            "missingRequiredPoses": self._missing_required_poses() if self.completed else 0,
            "samples": self.samples,
            "prompts": [asdict(value) for value in self.prompts],
            "capturePolicy": "one exact synchronized stereo pair per Space press",
            "semantics": "VRCFT Unified Expressions; wearer-relative directions",
        }
        self.path.parent.mkdir(parents=True, exist_ok=True)
        temporary = self.path.with_suffix(self.path.suffix + ".tmp")
        temporary.write_text(json.dumps(payload, indent=2), encoding="utf-8")
        temporary.replace(self.path)

    def render(
        self, strip: np.ndarray, labels_ready: bool, *,
        factory_values_static: bool = False,
        viewport: tuple[int, int] | None = None,
    ) -> np.ndarray:
        count = len(self.active_samples())
        cameras_ready = strip.shape == (400, 800)
        state = (self.current_index, count, self.message, self.completed,
                 labels_ready, factory_values_static, cameras_ready, self.pending_capture)
        # Only the two previews change with every frame. Keep text and the
        # decoded pose image out of the live camera redraw path.
        if self._view is None or self._view_state != state:
            self._view = self._render_card(count, labels_ready, factory_values_static, cameras_ready)
            self._view_state = state
        image = self._view.copy()
        if cameras_ready and not self.completed:
            for view, x in enumerate(CAMERA_X):
                panel = strip[:, view * 400:(view + 1) * 400]
                panel = cv2.resize(panel, (CAMERA_SIZE, CAMERA_SIZE), interpolation=cv2.INTER_AREA)
                target = image[CAMERA_Y:CAMERA_Y + CAMERA_SIZE, x:x + CAMERA_SIZE]
                cv2.cvtColor(panel, cv2.COLOR_GRAY2BGR, dst=target)
        return self._fit_viewport(image, viewport) if viewport is not None else image

    @staticmethod
    def _fit_viewport(image: np.ndarray, viewport: tuple[int, int]) -> np.ndarray:
        width, height = viewport
        if min(width, height) < 32:
            return image
        if abs(width * CALIBRATION_HEIGHT - height * CALIBRATION_WIDTH) <= CALIBRATION_WIDTH:
            return image
        # Win32 HighGUI stretches its image to the client rectangle. Pad to
        # the current aspect ratio while bounding rendering work at 1280x800.
        pixels = min(1.0, CALIBRATION_WIDTH / width, CALIBRATION_HEIGHT / height)
        width, height = round(width * pixels), round(height * pixels)
        scale = min(width / CALIBRATION_WIDTH, height / CALIBRATION_HEIGHT)
        content_width = round(CALIBRATION_WIDTH * scale)
        content_height = round(CALIBRATION_HEIGHT * scale)
        x, y = (width - content_width) // 2, (height - content_height) // 2
        content = cv2.resize(
            image, (content_width, content_height), interpolation=cv2.INTER_LINEAR,
        )
        return cv2.copyMakeBorder(content, y, height - content_height - y,
                                  x, width - content_width - x,
                                  cv2.BORDER_CONSTANT, value=BACKGROUND)

    def _pose_example(self) -> np.ndarray | None:
        if self._example_index == self.current_index:
            return self._example
        self._example_index, self._example = self.current_index, None
        if self._examples is None:
            try:
                index = json.loads((self._example_directory / "index.json").read_text(encoding="utf-8"))
                self._examples = index["poses"] if isinstance(index["poses"], dict) else {}
                metadata = index.get("poseMetadata")
                if isinstance(metadata, dict):
                    self._example_metadata = metadata
                if "imageSha256" in index:
                    hashes = index["imageSha256"]
                    self._example_checksums = hashes if isinstance(hashes, dict) else {}
            except (OSError, ValueError, TypeError, KeyError):
                self._examples = {}
        key = pose_example_key(self.current)
        metadata = self._example_metadata.get(key)
        view = metadata.get("view") if isinstance(metadata, dict) else None
        self._example_view = view if view in ("side", "three-quarter") else "front"
        filename = self._examples.get(key)
        if (not isinstance(filename, str) or filename != Path(filename).name
                or Path(filename).suffix.lower() not in {".png", ".jpg", ".jpeg"}):
            return None
        try:
            data = (self._example_directory / filename).read_bytes()
            if self._example_checksums is not None:
                if hashlib.sha256(data).hexdigest() != self._example_checksums.get(filename):
                    return None
            if data:
                self._example = cv2.imdecode(np.frombuffer(data, dtype=np.uint8), cv2.IMREAD_COLOR)
        except (OSError, ValueError, cv2.error):
            pass
        return self._example

    def _guidance(
        self, count: int, labels_ready: bool, cameras_ready: bool, factory_values_static: bool,
    ) -> tuple[str, str, tuple[int, int, int]]:
        if not cameras_ready:
            return "Waiting for both cameras", "Check the headset connection and camera stream.", WARNING
        if not labels_ready:
            return "Enable face tracking to save stills", "Turn on face sharing in your streaming app.", WARNING
        if self.pending_capture:
            return "Hold still", self.message, ACCENT

        # The receiver reports a blocked Space press while labels are absent.
        # Once packets return, that old warning must not obscure the next action.
        message = self.message if not self.message.startswith("Waiting for native face tracking") else ""
        if count >= self.current.recommended_captures:
            next_action = "finish" if self.current_index + 1 == len(self.prompts) else "move to the next pose"
            heading = f"Press Enter to {next_action}"
            detail = "Recommended count reached. Space saves another still."
        elif count >= self.current.minimum_captures:
            heading = "Minimum reached"
            remaining = self.current.recommended_captures - count
            detail = f"Save {remaining} more for best results or press Enter to continue."
        else:
            heading = "Hold the pose and press Space"
            remaining = self.current.minimum_captures - count
            detail = (f"Still saved. Take {remaining} more before moving on." if count
                      else "Check both views. Each press saves one pair on this PC.")
        if factory_values_static:
            detail = "Face values are steady. This pose still provides the tongue labels."
        return heading, message or detail, WARNING if factory_values_static else TEXT

    def _required_for_training(self, card: TongueStillPrompt) -> bool:
        # Mirror prepare_tongue_stills.validate_focused_arc_session. K still
        # skips this pose, but users need to know when that affects training.
        return self.session_type == "tongue-stereo-arc-v3" and (
            card.context.startswith("facial hair / ") or card.name.startswith("Mid diagonal ")
        )

    def _missing_required_poses(self) -> int:
        return sum(
            self._required_for_training(card) and len(self.active_samples(index)) < max(4, card.minimum_captures)
            for index, card in enumerate(self.prompts)
        )

    def _render_summary(self, image: np.ndarray) -> None:
        kept = [sample for sample in self.samples if not sample.get("excluded", False)]
        recorded = len({sample["promptIndex"] for sample in kept})
        missing = self._missing_required_poses()
        color = GOOD if kept and not missing else WARNING
        image[238:530, 198:1082] = PANEL
        image[238:530, 198:204] = color
        title = "Capture complete" if kept else "No stills saved"
        detail = ("Your stills are saved on this PC. Review the recording in Personalize."
                  if kept else "Start a new recording in Personalize to capture poses.")
        if missing and kept:
            title = "Recording needs more poses"
            detail = "Some required poses are incomplete. Record them again before training."
        _text(image, title, 246, 316, 1.18, color, 2)
        _text(image, f"Poses recorded   {recorded} of {len(self.prompts)}", 246, 383, 0.80, TEXT, 2)
        _text(image, f"Stereo pairs kept   {len(kept)}", 682, 383, 0.80, TEXT, 2)
        cv2.line(image, (246, 418), (1034, 418), BORDER)
        _text(image, detail, 246, 476, 0.69, MUTED, max_width=788)

    def _render_card(
        self, count: int, labels_ready: bool, factory_values_static: bool, cameras_ready: bool,
    ) -> np.ndarray:
        image = np.empty((CALIBRATION_HEIGHT, CALIBRATION_WIDTH, 3), dtype=np.uint8)
        image[:] = BACKGROUND
        current = self.current
        card, total = self.current_index + 1, len(self.prompts)
        _text(image, self.title, 28, 36, 0.67, ACCENT, 2)
        step_x = 28 + _text_width(self.title, 0.67, 2)
        cv2.line(image, (step_x + 21, 20), (step_x + 21, 39), BORDER)
        _text(image, f"Pose {card} of {total}", step_x + 42, 36, 0.66, TEXT, 2)
        image[54:59, 28:1252] = RAISED
        image[54:59, 28:28 + round(1224 * card / total)] = ACCENT

        if self.completed:
            self._render_summary(image)
            return image

        status = "Face tracking ready" if labels_ready else "Waiting for face tracking"
        color = GOOD if labels_ready else WARNING
        cv2.circle(image, (1236 - _text_width(status, 0.62), 30), 5, color, -1, cv2.LINE_AA)
        _right_text(image, status, 1252, 36, 0.62, color)
        _text(image, current.name, 28, 106, 1.24, TEXT, 2)
        if self._required_for_training(current):
            _right_text(image, "Required for training", 1252, 104, 0.62, WARNING, 2)
        lines = _instruction_lines(current.instruction, 1060, 0.75)
        for index, line in enumerate(lines):
            _text(image, line, 28, 143 + index * 27, 0.75, MUTED, max_width=1224)

        image[186:560, 28:696] = PANEL
        for camera, x, side in zip((2, 3), CAMERA_X, ("Left", "Right")):
            label = f"{side} view"
            _text(image, label, x, 218, 0.69, TEXT, 2)
            source = f"Live camera {camera}" if cameras_ready else f"Camera {camera}"
            _text(image, source, x + _text_width(label, 0.69, 2) + 16, 218, 0.58,
                  GOOD if cameras_ready else MUTED)
            if not cameras_ready:
                image[CAMERA_Y:CAMERA_Y + CAMERA_SIZE, x:x + CAMERA_SIZE] = INSET
                waiting = "Waiting for video"
                _text(image, waiting, x + (CAMERA_SIZE - _text_width(waiting, 0.62)) // 2,
                      CAMERA_Y + CAMERA_SIZE // 2, 0.62, MUTED)

        image[186:560, 712:1252] = PANEL
        _text(image, "Pose example", 732, 218, 0.69, ACCENT, 2)
        image[CAMERA_Y:CAMERA_Y + CAMERA_SIZE, 732:1232] = INSET
        example = self._pose_example()
        if example is not None:
            caption = {
                "front": "Mirrored to match you",
                "side": "Side view",
                "three-quarter": "Angled view - keep centered",
            }[self._example_view]
            _right_text(image, caption, 1232, 218, 0.56)
            height, width = example.shape[:2]
            scale = min(500 / width, CAMERA_SIZE / height)
            resized = cv2.resize(example, (round(width * scale), round(height * scale)),
                                 interpolation=cv2.INTER_AREA if scale < 1 else cv2.INTER_LINEAR)
            height, width = resized.shape[:2]
            x, y = 732 + (500 - width) // 2, CAMERA_Y + (CAMERA_SIZE - height) // 2
            image[y:y + height, x:x + width] = resized
        else:
            _text(image, "Example unavailable", 764, 382, 0.74, TEXT, 2)
            _text(image, "Follow the instructions above.", 764, 416, 0.63, MUTED)

        minimum, goal = current.minimum_captures, current.recommended_captures
        image[576:698, 28:1252] = RAISED
        _text(image, f"{count} {'still' if count == 1 else 'stills'} saved", 48, 622, 0.83, TEXT, 2)
        _right_text(image, f"{minimum} minimum  /  {goal} recommended", 524, 621, 0.56)
        for index in range(goal):
            left = 48 + round(482 * index / goal)
            right = 42 + round(482 * (index + 1) / goal)
            image[646:656, left:right] = ACCENT if index < count else BORDER
        cv2.line(image, (550, 598), (550, 675), BORDER)
        heading, detail, color = self._guidance(count, labels_ready, cameras_ready, factory_values_static)
        _text(image, heading, 576, 626, 0.85, color, 2, max_width=656)
        _text(image, detail, 576, 660, 0.61, MUTED, max_width=656)

        primary = None
        if count >= goal and not self.pending_capture:
            primary = "Enter"
        elif labels_ready and cameras_ready and not self.pending_capture:
            primary = "Space"
        image[718:, :] = INSET
        actions = (
            (28, "Space", "Save still"), (251, "Enter", "Finish" if card == total else "Next pose"),
            (487, "X", "Undo still"), (675, "B", "Previous pose"),
            (898, "K", "Skip pose"), (1087, "Q", "Stop safely"),
        )
        for x, key, action in actions:
            width = _text_width(key, 0.64, 2) + 26
            image[740:778, x:x + width] = ACCENT if key == primary else RAISED
            _text(image, key, x + 13, 766, 0.64, INSET if key == primary else TEXT, 2)
            _text(image, action, x + width + 12, 766, 0.62, TEXT if key == primary else MUTED)
        return image
