# /// script
# requires-python = ">=3.12"
# dependencies = ["omfiles==1.2.0", "numpy==2.5.5"]
# ///
"""
Makes the synthetic PFOR_DELTA2D (floats scaled to 32-bit integers) test file in ../TestData with Open-Meteo's own
encoder, then reads it back and checks every value bit for bit. Only needed to change the file: the tests read the
committed copy.

Run it in the devcontainer, from any folder:

    uv run tests/OpenMeteo.OmFiles.Tests/TestDataScripts/make_pfor_delta2d_file.py

The values are formulas that the C# tests repeat. They give the integer v that is stored, so that the writer's rounding
can't make the two disagree. The float is v / scale - add in float32, as in C#, or NaN where v is missing.

pfor_delta2d.om, whose root is a group of three arrays:

    series [1, 3000] in chunks of [1, 1024], scale 10, add 0
        cell < 1024:  100 + cell * 37
        cell < 2048:  cell % 50 == 0 ? 60000 : cell % 7 * 3 - 10
        otherwise:    cell % 64 == 0 ? missing : cell * 7919 % 100003

    grid [30, 25] in chunks of [20, 20], scale 10, add 0
        (row + column) % 9 == 4 ? missing : 30000 + row * 977 - column * 1301

    cube [5, 7, 10] in chunks of [2, 3, 4], scale 20, add 100, where cell = (layer * 7 + row) * 10 + column
        cell % 11 == 3 ? missing : layer * 1000 + row * 100 - column * 7 - 500
"""

from pathlib import Path

import numpy as np
from omfiles import OmFileReader, OmFileWriter

TEST_DATA = Path(__file__).resolve().parent.parent / "TestData"

f32 = np.float32

# The integer that PFOR_DELTA2D stores for a missing value
MISSING = 2**31 - 1


def series() -> np.ndarray:
    cell = np.arange(3000)
    stored = np.select(
        [cell < 1024, cell < 2048],
        [100 + cell * 37, np.where(cell % 50 == 0, 60000, cell % 7 * 3 - 10)],
        np.where(cell % 64 == 0, MISSING, cell * 7919 % 100003),
    )
    return stored.reshape(1, 3000)


def grid() -> np.ndarray:
    row, column = np.indices((30, 25))
    return np.where((row + column) % 9 == 4, MISSING, 30000 + row * 977 - column * 1301)


def cube() -> np.ndarray:
    shape = (5, 7, 10)
    cell = np.arange(np.prod(shape)).reshape(shape)
    layer, row, column = np.indices(shape)
    return np.where(cell % 11 == 3, MISSING, layer * 1000 + row * 100 - column * 7 - 500)


# Name, stored integers, chunks, scale and add offset
ARRAYS = [
    ("series", series(), (1, 1024), 10, 0),
    ("grid", grid(), (20, 20), 10, 0),
    ("cube", cube(), (2, 3, 4), 20, 100),
]


def to_float(stored: np.ndarray, scale: int, add: int) -> np.ndarray:
    return np.where(stored == MISSING, f32(np.nan), stored.astype(f32) / f32(scale) - f32(add))


def check(reader: OmFileReader, values: np.ndarray, chunks: tuple[int, ...]) -> None:
    assert (reader.shape, reader.chunks) == (values.shape, chunks), f"{reader.name}: {reader.shape}, {reader.chunks}"
    assert reader.dtype == f32 and reader.compression_name == "pfor_delta_2d", f"{reader.name}: {reader.compression_name}"
    # Reading drops dimensions of 1
    read = np.ascontiguousarray(reader[...]).reshape(values.shape)
    # Bits, but any NaN equals any other, because omfiles and C# use different ones
    same = (read.view(np.uint32) == values.view(np.uint32)) | (np.isnan(read) & np.isnan(values))
    assert same.all(), f"{reader.name}: {np.count_nonzero(~same)} values differ"
    print(f"{reader.name} {list(values.shape)}: {values.size} values match")


def main() -> None:
    path = TEST_DATA / "pfor_delta2d.om"
    writer = OmFileWriter(str(path))
    children = []
    for name, stored, chunks, scale, add in ARRAYS:
        values = to_float(stored, scale, add)
        # A float64 slipping in would be rounded twice, or stored as doubles
        assert values.dtype == f32, f"{name} is {values.dtype}"
        children.append(
            writer.write_array(
                values, chunks=list(chunks), scale_factor=scale, add_offset=add, compression="pfor_delta_2d", name=name
            )
        )
    writer.close(writer.write_group(name="", children=children))

    with OmFileReader(str(path)) as root:
        for name, stored, chunks, scale, add in ARRAYS:
            check(root.get_child_by_name(name), to_float(stored, scale, add), chunks)


if __name__ == "__main__":
    main()
