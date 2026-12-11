namespace OpenMeteo.OmFiles;

/// <summary>Data type of an OM variable (OmDataType_t in the upstream format).</summary>
public enum OmDataType : byte
{
    None = 0,
    Int8 = 1, UInt8 = 2, Int16 = 3, UInt16 = 4, Int32 = 5, UInt32 = 6, Int64 = 7, UInt64 = 8,
    Float = 9, Double = 10, String = 11,
    Int8Array = 12, UInt8Array = 13, Int16Array = 14, UInt16Array = 15, Int32Array = 16,
    UInt32Array = 17, Int64Array = 18, UInt64Array = 19, FloatArray = 20, DoubleArray = 21,
    StringArray = 22,
}

public class OmFileException(string message) : Exception(message);
