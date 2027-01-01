"""Packs publish/linux-x64 as the Linux release files:

  FITSCalibrator-v<version>-linux-x64.tar.gz   what Update Now installs (sign it: it needs a .sig)
  FITSCalibrator-v<version>-linux-x64.zip      only so that 3.1.0 and older, which look for a zip, notice the release

Publish first, as a folder and not a single file (Update Now reads the version from FITSCalibrator.dll):
  dotnet publish FITSCalibrator.csproj -c Release -r linux-x64 --self-contained true -o publish/linux-x64
Then: python tools/pack_linux.py [publish folder] [output folder]

Both hold one folder, FITSCalibrator. Windows has no execute permission to keep, so the modes are set here: 755 for the
programs and folders, 644 for the rest, owner root.
"""
import os, re, sys, tarfile, zipfile

root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
src = sys.argv[1] if len(sys.argv) > 1 else os.path.join(root, "publish", "linux-x64")
out = sys.argv[2] if len(sys.argv) > 2 else os.path.join(root, "publish")
version = re.search(r"<Version>(.+?)</Version>", open(os.path.join(root, "FITSCalibrator.csproj"), encoding="utf-8").read()).group(1)
version = os.environ.get("FC_PACK_VERSION", version)      # test builds
for need in ("FITSCalibrator", "FITSCalibrator.dll", "LICENSE"):
    if not os.path.isfile(os.path.join(src, need)):
        sys.exit(f"{src} has no {need}: publish it as described at the top of this script")

files = []
for folder, dirs, names in os.walk(src):
    dirs.sort()
    rel = os.path.relpath(folder, src).replace("\\", "/")
    inside = "FITSCalibrator" if rel == "." else f"FITSCalibrator/{rel}"
    files.append((folder, inside, 0o755))
    for n in sorted(names):
        if not n.endswith(".pdb"):
            files.append((os.path.join(folder, n), f"{inside}/{n}", 0o755 if n in ("FITSCalibrator", "createdump") else 0o644))

base = os.path.join(out, f"FITSCalibrator-v{version}-linux-x64")
with tarfile.open(base + ".tar.gz", "w:gz") as tar:
    for path, name, mode in files:
        info = tar.gettarinfo(path, name)
        info.mode, info.uid, info.gid, info.uname, info.gname = mode, 0, 0, "root", "root"
        if info.isfile():
            with open(path, "rb") as f:
                tar.addfile(info, f)
        else:
            tar.addfile(info)
with zipfile.ZipFile(base + ".zip", "w", zipfile.ZIP_DEFLATED) as z:
    for path, name, mode in files:
        if os.path.isfile(path):
            info = zipfile.ZipInfo.from_file(path, name)
            info.create_system, info.external_attr, info.compress_type = 3, (0o100000 | mode) << 16, zipfile.ZIP_DEFLATED
            with open(path, "rb") as f:
                z.writestr(info, f.read())
for p in (base + ".tar.gz", base + ".zip"):
    print(f"{p}  {os.path.getsize(p) / 1048576:.1f} MB")
