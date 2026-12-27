"""Make the Python 2.2.3 reference outputs that Tests/Validation compares the C# engine against.

Usage (no -I: numpy/astropy/ccdproc are in the user site-packages):
    python make_ref.py <2.2.3 source folder> <data folder>

<data folder>/inputs must hold:
    lights/        3+ raw lights (.fits); the first 3 by name are used
    master_dark_*.fits, master_flat_*.fits   one of each
    rawflats_R/    raw flats (.fits) for the raw-mode and Create Master cases
Writes <data folder>/ref/{A,C,B,M} and <data folder>/ref/expected.txt. Refuses to overwrite ref/.
"""
import sys, glob, struct, threading
from pathlib import Path

sys.stdout.reconfigure(encoding="utf-8")  # 2.2.3 logs arrows etc.
sys.dont_write_bytecode = True             # leave no __pycache__ in the 2.2.3 folder
src, data = Path(sys.argv[1]), Path(sys.argv[2])
sys.path.insert(0, str(src))
import fits_solver as fsv
import astropy.units as u
from astropy.nddata import CCDData

class Log:
    def info(self, m): print("INFO", m)
    warn = error = success = detail = info
lg = Log()

inp, ref = data / "inputs", data / "ref"
if ref.exists():
    sys.exit(f"{ref} already exists; delete it first to rebuild the references.")
ref.mkdir()
lights = sorted(glob.glob(str(inp / "lights" / "*.fits")))[:3]
dark_p, = glob.glob(str(inp / "master_dark_*.fits"))
flat_p, = glob.glob(str(inp / "master_flat_*.fits"))
raw = inp / "rawflats_R"

dark = CCDData.read(dark_p, unit=u.adu); flat = CCDData.read(flat_p, unit=u.adu)
m = flat.data.mean(); flat_hex = struct.pack('>f', m).hex()
print("FLATMEAN", repr(m), m.dtype, flat_hex)
for name, (b, d, f) in {"A": (None, dark, flat), "C": (dark, dark, flat)}.items():
    od = ref / name; od.mkdir()
    for lp in lights: fsv.calibrate_file(Path(lp), od, d, f, b, lg)
# Raw-mode flat (sigma 5) -> calibrate one light
rawflat = fsv.build_master(raw, "Flat", lg)
m2 = rawflat.data.mean()
print("RAWFLATMEAN", repr(m2), m2.dtype, "mask", None if rawflat.mask is None else int(rawflat.mask.sum()))
od = ref / "B"; od.mkdir()
fsv.calibrate_file(Path(lights[0]), od, dark, rawflat, None, lg)
# Create Master mode, sigma 3
od = ref / "M"; od.mkdir()
fsv.build_and_save_master(raw, od, "flat", 3.0, lg, None, threading.Event())
(ref / "expected.txt").write_text(f"FLATMEAN_HEX {flat_hex}\nRAWFLATMEAN {float(m2)!r}\nPYTHON_VERSION {fsv.VERSION}\n")
print("LIGHTS", lights)
