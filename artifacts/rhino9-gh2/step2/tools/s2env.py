# Step 2 — where things are, and the one rule that guards every destructive call.
import os
from dataclasses import dataclass
from pathlib import Path

ROOK_NATIVE = "a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906"
ROOK_COMPANION = "b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b"
ROOK2_COMPANION = "f395775e-5a70-42ab-9691-52d258802375"
IDS = (ROOK_NATIVE, ROOK_COMPANION, ROOK2_COMPANION)
TEST_ACCOUNT = "rook-testing-user"
STEP2 = Path(__file__).resolve().parent.parent


class NotDisposable(Exception):
    pass


@dataclass
class Roots:
    reg: str                 # under HKEY_CURRENT_USER, e.g. Software\McNeel\Rhinoceros
    reg_hklm: str | None     # under HKEY_LOCAL_MACHINE, read only; None in tests
    appdata: Path            # %APPDATA%\McNeel\Rhinoceros
    localappdata: Path       # %LOCALAPPDATA%\McNeel\Rhinoceros
    programdata: Path        # C:\ProgramData\McNeel (listed, never written)
    rook_local: Path         # %LOCALAPPDATA%\Rook (listed; RookNative writes its discovery records here)
    rook_roaming: Path       # %APPDATA%\Rook (listed)
    temp_rook: Path          # %TEMP%\rook (listed)
    store: Path              # where recorded baselines are kept
    test: bool = False


def real_roots() -> Roots:
    e = os.environ
    return Roots(
        reg=r"Software\McNeel\Rhinoceros", reg_hklm=r"SOFTWARE\McNeel\Rhinoceros",
        appdata=Path(e["APPDATA"]) / "McNeel" / "Rhinoceros", localappdata=Path(e["LOCALAPPDATA"]) / "McNeel" / "Rhinoceros",
        programdata=Path(e.get("ProgramData", r"C:\ProgramData")) / "McNeel", rook_local=Path(e["LOCALAPPDATA"]) / "Rook",
        rook_roaming=Path(e["APPDATA"]) / "Rook", temp_rook=Path(e.get("TEMP", e["LOCALAPPDATA"] + r"\Temp")) / "rook",
        store=STEP2 / "store" / e.get("USERNAME", "unknown").lower(), test=False)


def require_disposable(roots: Roots, what: str):
    """Deleting or writing Rhino's per-user state is allowed in a test tree or in the disposable test account only."""
    if roots.test and "RookStep2Test" in roots.reg:
        return
    user = os.environ.get("USERNAME", "").lower()
    if not roots.test and user == TEST_ACCOUNT and roots.reg == r"Software\McNeel\Rhinoceros":
        return
    raise NotDisposable("%s is refused: this is not the test tree and the signed-in user is '%s', not '%s'" % (what, user, TEST_ACCOUNT))


def managed(roots: Roots):
    """What a baseline records and puts back: Rhino 9's per-user state and Rook's footprint for Rhino 8."""
    return {
        "reg": [roots.reg + r"\9.0"] + [roots.reg + r"\8.0\Plug-Ins\%s" % i for i in IDS],
        "dirs": [roots.appdata / "9.0", roots.appdata / "packages" / "9.0", roots.localappdata / "9.0",
                 roots.appdata / "8.0" / "Plug-ins" / "RookNative"],
    }
