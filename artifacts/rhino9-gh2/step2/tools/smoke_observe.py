# Step 2 — one real start of Rhino, watched from outside and closed again. Changes nothing itself; safe in any profile.
#   python -I smoke_observe.py [9.0|8.0] [out.json]
import json, os, sys
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import observe, s2env, snap  # noqa: E402

sys.stdout.reconfigure(encoding="utf-8")
ver = sys.argv[1] if len(sys.argv) > 1 else "9.0"
out = Path(sys.argv[2]) if len(sys.argv) > 2 else s2env.STEP2 / "evidence" / "smoke" / ("observe-rhino%s.json" % ver[0])
exe, v = observe.rhino_exe(ver)
if not exe:
    print("no Rhino %s: %s" % (ver, v)); sys.exit(2)
if observe.rhino_running():
    print("a Rhino is running; not started"); sys.exit(2)
host = observe.RhinoHost(s2env.real_roots(), exe, major=ver[0])
host.extra_args = sys.argv[3:]          # e.g. /safemode: Rhino without plug-ins, the case this observer must report as not ready
h = host.start()
obs = host.observe(h, attended=False)
obs["closed"] = host.close(h)
obs["rhino"] = v
snap.save(obs, out)
for k in ("pid", "rhino", "ready", "native_path", "companion_path", "runtime_module", "gh_routes", "module_count", "seconds", "stopped_watching_because", "first_seen_at_seconds", "closed"):
    print("%-26s %s" % (k, obs.get(k)))
print("windows:", [w["title"] for w in obs["windows"] if w["title"]])
print("rook files read:", {k: v["path"] for k, v in obs["files"].items()})
print("written:", out)
