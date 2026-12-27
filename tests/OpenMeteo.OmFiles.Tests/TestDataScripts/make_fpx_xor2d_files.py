# /// script
# requires-python = ">=3.12"
# dependencies = ["omfiles==1.2.0", "numpy==2.5.5"]
# ///
"""
Makes the synthetic FPX_XOR2D (lossless float) test files in ../TestData with Open-Meteo's own encoder, then reads
them back and checks every value bit for bit. Only needed to change the files: the tests read the committed copies.

Run it in the devcontainer, from any folder:

    uv run tests/OpenMeteo.OmFiles.Tests/TestDataScripts/make_fpx_xor2d_files.py

The values are formulas that the C# tests repeat, so every step is in float32, as in C#. All are written as C#:

fpx_xor2d_1d.om, whose root is the array:

    degrees [1, 3000] in chunks of [1, 1024]
        cell < 1024:  48 + cell * 0.001f
        cell < 1400:  -114.25f
        cell < 2048:  cell % 50 == 0 ? -179.5f : 10.5f + cell % 7 * 0.25f
        otherwise:    cell % 64 == 0 ? -cell * 0.37f : 1 + cell % 5 * MathF.ScaleB(1, -23)

fpx_xor2d_multi_row.om, whose root is a group of three arrays:

    grid [30, 25] in chunks of [20, 20]
        50 + row * 0.1f - column * 0.07f

    cube [5, 7, 10] in chunks of [2, 3, 4], where cell = (layer * 7 + row) * 10 + column. The first match wins:
        cell % 11 == 3:   float.NaN
        cell % 13 == 5:   float.PositiveInfinity
        cell % 17 == 7:   float.NegativeInfinity
        cell % 19 == 9:   -0f
        otherwise:        layer * 100 + row * 10 + column * 0.1f

    stripes [3, 100] in one chunk. Every difference the encoder packs is the same, which it stores as one value:
        row % 2 == 0 && column % 2 == 0 ? 0.1f : 0
"""

from pathlib import Path

import numpy as np
from omfiles import OmFileReader, OmFileWriter

TEST_DATA = Path(__file__).resolve().parent.parent / "TestData"

f32 = np.float32

# C#'s float.NaN has its sign bit set and NumPy's doesn't. The tests compare bits, so write C#'s.
CSHARP_NAN = np.array([0xFFC00000], dtype=np.uint32).view(f32)[0]


def degrees() -> np.ndarray:
    cell = np.arange(3000)
    values = np.select(
        [cell < 1024, cell < 1400, cell < 2048],
        [
            f32(48) + cell.astype(f32) * f32(0.001),
            np.full(cell.shape, f32(-114.25)),
            np.where(cell % 50 == 0, f32(-179.5), f32(10.5) + (cell % 7).astype(f32) * f32(0.25)),
        ],
        np.where(cell % 64 == 0, (-cell).astype(f32) * f32(0.37), f32(1) + (cell % 5).astype(f32) * f32(2**-23)),
    )
    return values.reshape(1, 3000)


def grid() -> np.ndarray:
    row, column = np.indices((30, 25)).astype(f32)
    return f32(50) + row * f32(0.1) - column * f32(0.07)


def cube() -> np.ndarray:
    shape = (5, 7, 10)
    cell = np.arange(np.prod(shape)).reshape(shape)
    layer, row, column = np.indices(shape).astype(f32)
    return np.select(
        [cell % 11 == 3, cell % 13 == 5, cell % 17 == 7, cell % 19 == 9],
        [np.full(shape, value, f32) for value in (CSHARP_NAN, f32(np.inf), f32(-np.inf), f32(-0.0))],
        layer * f32(100) + row * f32(10) + column * f32(0.1),
    )


def stripes() -> np.ndarray:
    row, column = np.indices((3, 100))
    return np.where((row % 2 == 0) & (column % 2 == 0), f32(0.1), f32(0))


def write_array(writer: OmFileWriter, name: str, values: np.ndarray, chunks: list[int]):
    # A float64 slipping in would be rounded twice, or stored as doubles
    assert values.dtype == f32, f"{name} is {values.dtype}"
    return writer.write_array(values, chunks=chunks, compression="fpx_xor_2d", name=name)


def check(reader: OmFileReader, values: np.ndarray, chunks: tuple[int, ...]) -> None:
    assert (reader.shape, reader.chunks) == (values.shape, chunks), f"{reader.name}: {reader.shape}, {reader.chunks}"
    assert reader.dtype == f32 and reader.compression_name == "fpx_xor_2d", f"{reader.name}: {reader.compression_name}"
    # Reading drops dimensions of 1. Bits, because NaN != NaN and -0 == 0
    read = np.ascontiguousarray(reader[...]).reshape(values.shape)
    different = np.count_nonzero(read.view(np.uint32) != values.view(np.uint32))
    assert different == 0, f"{reader.name}: {different} values differ"
    print(f"{reader.name} {list(values.shape)}: {values.size} values match")


def main() -> None:
    path = TEST_DATA / "fpx_xor2d_1d.om"
    writer = OmFileWriter(str(path))
    writer.close(write_array(writer, "degrees", degrees(), [1, 1024]))
    with OmFileReader(str(path)) as root:
        check(root, degrees(), (1, 1024))

    path = TEST_DATA / "fpx_xor2d_multi_row.om"
    writer = OmFileWriter(str(path))
    children = [
        write_array(writer, "grid", grid(), [20, 20]),
        write_array(writer, "cube", cube(), [2, 3, 4]),
        write_array(writer, "stripes", stripes(), [3, 100]),
    ]
    writer.close(writer.write_group(name="", children=children))
    with OmFileReader(str(path)) as root:
        check(root.get_child_by_name("grid"), grid(), (20, 20))
        check(root.get_child_by_name("cube"), cube(), (2, 3, 4))
        check(root.get_child_by_name("stripes"), stripes(), (3, 100))


if __name__ == "__main__":
    main()
