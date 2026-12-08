# Step 2, Task 4 — run sheet for `rook-testing-user`

What this measures: how Rhino 9 comes to know Rook's two plug-ins, from files and records put there beforehand.
Nothing is installed. Rook is never called. Nothing presses a key in Rhino.

## What it does to the account

- It records the account as it finds it, and puts that back at the end.
- In between it deletes and rewrites, many times, **in this account only**: Rhino 9's per-user settings
  (`HKCU\Software\McNeel\Rhinoceros\9.0`, `%APPDATA%\McNeel\Rhinoceros\9.0`, `…\packages\9.0`,
  `%LOCALAPPDATA%\McNeel\Rhinoceros\9.0`) and Rook's plug-in folder and two records for Rhino 8
  (`…\8.0\Plug-ins\RookNative`, `HKCU\…\8.0\Plug-Ins\{two ids}`).
- It refuses to run under any other user name.
- Copies of the account's Rhino 9 state are kept in `C:\UDEV\Rook\artifacts\rhino9-gh2\step2\store\rook-testing-user\`.

## Before

Nothing has to be installed: Python, Rhino 9, the tools and the 93 plug-in files are already on this machine and
readable from this account. Have ready: this account's sign-in, and your Rhino account for Rhino 9's first start here.

Sign in to Windows as `rook-testing-user` with **Switch user** (do not sign out of your own account; what runs there
keeps running). Close every Rhino in this account. Open a terminal.

A Rhino left open in your own account does not stop the run; it is recorded with every start. Not known: whether
your Rhino licence lets Rhino run in both accounts at once. If Rhino 9 complains about the licence here, close Rhino
in your own account and tell Claude.

```powershell
& "C:\Program Files\Python312\python.exe" -I C:\UDEV\Rook\artifacts\rhino9-gh2\step2\tools\run_cases.py preflight
```

It changes nothing. It must end with "Preflight passed".

## Part 1 — attended, about 15 minutes

```powershell
& "C:\Program Files\Python312\python.exe" -I C:\UDEV\Rook\artifacts\rhino9-gh2\step2\tools\run_cases.py attended
```

1. Rhino 9 starts as if for the first time in this account. Answer whatever it asks (licence, sign-in, anything
   else) as you normally would. **When Rhino is open and idle, close it yourself.**
2. The script checks that it can put the "never started" state back. If it prints `STOP`, run the `finish` line
   below and tell Claude.
3. Three cases follow, each from "never started": Rhino starts and closes by itself, twice per case, and a case
   that loaded Rook on its first start is run once more. Each first start may show Rhino's own windows again:
   answer them as before. If the terminal is still waiting when Rhino is open and idle, **press Enter in the
   terminal** (not in Rhino). Do not close Rhino yourself in this part.

## Part 2 — unattended, about 30 to 45 minutes

Eleven cases, each once, then a second run of the ones that loaded Rook on their first start. Rhino 9 starts and
closes by itself about thirty times. A Rhino that does not become ready or does not close in time is recorded and
ended. At the end the account is put back as it was found. Choose one of the two ways.

### 2a — in the background, while you work in your own account

```powershell
& "C:\Program Files\Python312\python.exe" -I C:\UDEV\Rook\artifacts\rhino9-gh2\step2\tools\run_cases.py unattended background
```

1. Stay for the first minute and a half: Rhino 9 starts once without Rook and closes by itself.
2. When the terminal says **NOW SWITCH USER**, use Start, your picture, **Switch user**, and sign in to your own
   account. Locking the screen is not enough, and do not sign out of this account. You have ten minutes.
3. Work as usual. Do not switch back into this account until about 45 minutes have passed: a start during which
   someone is back at this account's screen is recorded as such.

Once you are away, Rhino 9 is started once more without Rook. Only if it starts and closes normally there too do
the cases run. If it does not, no case is run, the account is put back as found, and the terminal says `STOP` with
the reason; then use 2b. This has not been tried before: whether Rhino 9 starts normally in an account that does
not have the screen is exactly what that second start shows.

### 2b — at the screen, leaving the machine alone

```powershell
& "C:\Program Files\Python312\python.exe" -I C:\UDEV\Rook\artifacts\rhino9-gh2\step2\tools\run_cases.py unattended
```

## If something goes wrong

```powershell
& "C:\Program Files\Python312\python.exe" -I C:\UDEV\Rook\artifacts\rhino9-gh2\step2\tools\run_cases.py finish
```

Puts the account back as it was found. Safe to run at any time once Part 1 has started. It refuses while a Rhino is
open in this account: close it first (after a background run that stopped, look for one that was left open).

## Afterwards

Nothing to send. The results are in `C:\UDEV\Rook\artifacts\rhino9-gh2\step2\evidence\task4\rook-testing-user\`;
tell Claude the run is done, and anything Rhino asked that you did not expect.
