"""Fixtures for Tests/Compression, made with astropy (whose tile compression is CFITSIO's own C code),
so the test checks FITS Calibrator's reader and writer against an independent implementation.

Usage:
  python make_fixtures.py <scratchDir> [--nina <a NINA .fits.fz light>]
      scratchDir must hold raw.fits (an uncompressed ASI183 light). Writes, next to it:
        raw_RICE_1.fits.fz, raw_GZIP_2.fits.fz      the raw frame, losslessly compressed
        raw_HCOMPRESS_1.fits.fz                     a type FITS Calibrator must refuse with a clear message
        float_RICE_1_d2.fits.fz                     a float image, RICE_1, quantize 16, SUBTRACTIVE_DITHER_2
        float_RICE_1_d2_decoded.fits                astropy's decoding of it (float32)
        cube_RICE_1.fits.fz                         a 3-plane cube (must be refused, not read as one plane)
        nina.fits.fz + nina_decoded.fits            with --nina: a real NINA file and astropy's decoding
  python make_fixtures.py decode <in.fits.fz> <out.fits>
      astropy's decoding of a file FITS Calibrator wrote (the test calls this when FC_PYTHON is set).
"""
import shutil
import sys

import numpy as np
from astropy.io import fits


def decode(src, dst):
    with fits.open(src) as h:
        hdu = next(x for x in h if x.data is not None and x.data.ndim == 2)
        fits.PrimaryHDU(hdu.data.astype(np.float32)).writeto(dst, overwrite=True)


def main(root, nina=None):
    raw = fits.getdata(f"{root}/raw.fits")
    hdr = fits.getheader(f"{root}/raw.fits")
    for cmp in ("RICE_1", "GZIP_2", "HCOMPRESS_1"):
        fits.HDUList([fits.PrimaryHDU(), fits.CompImageHDU(raw, hdr, compression_type=cmp)]).writeto(
            f"{root}/raw_{cmp}.fits.fz", overwrite=True)

    flt = (raw.astype(np.float32) * np.float32(0.7311) - np.float32(200.5)).astype(np.float32)
    fits.HDUList([fits.PrimaryHDU(), fits.CompImageHDU(flt, compression_type="RICE_1", quantize_level=16,
                                                       quantize_method=2, dither_seed=1234)]).writeto(
        f"{root}/float_RICE_1_d2.fits.fz", overwrite=True)
    decode(f"{root}/float_RICE_1_d2.fits.fz", f"{root}/float_RICE_1_d2_decoded.fits")

    cube = np.stack([raw[:64, :128]] * 3)
    fits.HDUList([fits.PrimaryHDU(), fits.CompImageHDU(cube, compression_type="RICE_1")]).writeto(
        f"{root}/cube_RICE_1.fits.fz", overwrite=True)

    if nina:
        shutil.copyfile(nina, f"{root}/nina.fits.fz")
        decode(nina, f"{root}/nina_decoded.fits")


if __name__ == "__main__":
    if len(sys.argv) >= 4 and sys.argv[1] == "decode":
        decode(sys.argv[2], sys.argv[3])
    else:
        main(sys.argv[1], sys.argv[3] if len(sys.argv) >= 4 and sys.argv[2] == "--nina" else None)
