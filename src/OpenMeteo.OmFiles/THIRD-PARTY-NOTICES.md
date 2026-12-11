# Third-party notices

The decoder in this package (`Compression/TurboPfor.cs` and the chunk decoding in `OmVariable.cs`) is a C#
translation of parts of [open-meteo/om-file-format](https://github.com/open-meteo/om-file-format), licensed
under the GNU General Public License v2.0. That code includes parts of TurboPFor
(Copyright (C) powturbo 2013-2019, GPL v2 or later).

Because it is derived from GPL-2.0 code, this package is licensed GPL-2.0. Applications that reference it
should check what that means for their own licensing.

OM data published by Open-Meteo is licensed separately, under CC BY 4.0. The test fixture in
`tests/OpenMeteo.OmFiles.Tests/TestData` is Open-Meteo data (https://open-meteo.com).
