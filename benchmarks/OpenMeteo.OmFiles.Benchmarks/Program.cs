using BenchmarkDotNet.Running;
using OpenMeteo.OmFiles;
using OpenMeteo.OmFiles.Benchmarks;

if (args is ["inspect", var path])
{
    // Print the variable tree of an OM file.
    using var file = await OmFileReader.OpenFileAsync(path);
    await Dump(file.Root, 0);
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(ReadBenchmarks).Assembly).Run(args);

static async Task Dump(OmVariable v, int depth)
{
    var info = v.IsArray
        ? $"dims=[{string.Join(",", v.Dimensions)}] chunks=[{string.Join(",", v.Chunks)}] compression={v.CompressionType} scale={v.ScaleFactor}"
        : v.DataType == OmDataType.String ? $"\"{v.ReadString()}\"" : "";
    Console.WriteLine($"{new string(' ', depth * 2)}{v.Name}: {v.DataType} {info}");
    for (var i = 0; i < v.ChildCount; i++)
        await Dump(await v.GetChildAsync(i), depth + 1);
}
