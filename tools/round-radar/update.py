"""Copy the price check and regex screens, built from PoE2 Round Radar, into Web/Tools (embedded in the exe).
    python tools/round-radar/update.py <folder of the poe2-round-radar app> [--build]
The screens' source lives there (https://github.com/ThePoyer/poe2-round-radar, MIT); renderer/plus/ is what changes for the Plus: the
bridge to this radar and the list of pages. Never edit Web/Tools by hand."""
import os, shutil, subprocess, sys

app = os.path.abspath(sys.argv[1]); out = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "src", "POE2Overlay.App", "Web", "Tools"))
if "--build" in sys.argv: subprocess.run("npx ng build --configuration plus", cwd=app, shell=True, check=True)
src = os.path.join(app, "dist", "plus", "browser")
if not os.path.exists(os.path.join(src, "index.html")): sys.exit("Build it first (--build).")
shutil.rmtree(out, ignore_errors=True); shutil.copytree(src, out)
print(len([f for _, _, fs in os.walk(out) for f in fs]), "files in", out)
