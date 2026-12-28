using System.Reflection;
using Mono.Cecil;

namespace BarotraumaPublicizer;

/// <summary>
/// Generates compile-time-only publicized copies of Barotrauma.dll and BarotraumaCore.dll
/// directly from the local Barotrauma installation using Barotrauma's bundled Mono.Cecil.dll.
/// Never modifies the game installation files.
/// </summary>
internal static class Program
{
    private static readonly string[] TargetAssemblies = ["Barotrauma.dll", "BarotraumaCore.dll"];

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: BarotraumaPublicizer <BarotraumaInstallDir> <OutputDir>");
            return 2;
        }

        var gameDir = Path.GetFullPath(args[0]);
        var outDir = Path.GetFullPath(args[1]);

        if (!Directory.Exists(gameDir))
        {
            Console.Error.WriteLine($"[BarotraumaPublicizer] Barotrauma directory not found: {gameDir}");
            return 1;
        }

        Directory.CreateDirectory(outDir);
        var toolWriteTicks = File.GetLastWriteTimeUtc(Assembly.GetExecutingAssembly().Location).Ticks;

        foreach (var fileName in TargetAssemblies)
        {
            var srcPath = Path.Combine(gameDir, fileName);
            if (!File.Exists(srcPath))
            {
                Console.Error.WriteLine($"[BarotraumaPublicizer] Required game assembly not found: {srcPath}");
                return 1;
            }

            var dstPath = Path.Combine(outDir, fileName);
            var stampPath = dstPath + ".stamp";
            var srcInfo = new FileInfo(srcPath);
            var expectedStamp = $"{srcInfo.Length}:{srcInfo.LastWriteTimeUtc.Ticks}:{toolWriteTicks}";

            if (File.Exists(dstPath) &&
                File.Exists(stampPath) &&
                string.Equals(File.ReadAllText(stampPath).Trim(), expectedStamp, StringComparison.Ordinal))
            {
                continue;
            }

            PublicizeAssembly(srcPath, dstPath, gameDir);
            File.WriteAllText(stampPath, expectedStamp);
            Console.WriteLine($"[BarotraumaPublicizer] Publicized {fileName} -> {dstPath}");
        }

        return 0;
    }

    private static void PublicizeAssembly(string srcPath, string dstPath, string gameDir)
    {
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(gameDir);

        var readerParams = new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadWrite = false,
            InMemory = true
        };

        using var assembly = AssemblyDefinition.ReadAssembly(srcPath, readerParams);
        foreach (var module in assembly.Modules)
        {
            foreach (var type in module.Types)
            {
                PublicizeType(type);
            }
        }

        var tmpPath = dstPath + ".tmp";
        assembly.Write(tmpPath);
        File.Move(tmpPath, dstPath, overwrite: true);
    }

    private static void PublicizeType(TypeDefinition type)
    {
        if (type.Name == "<Module>")
        {
            return;
        }

        if (!type.Name.Contains('<'))
        {
            if (type.IsNested)
            {
                if (!type.IsNestedPublic)
                {
                    type.IsNestedPublic = true;
                }
            }
            else if (!type.IsPublic)
            {
                type.IsPublic = true;
            }
        }

        var eventNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ev in type.Events)
        {
            eventNames.Add(ev.Name);
        }

        foreach (var method in type.Methods)
        {
            if (!method.IsPublic && !method.Name.Contains('<'))
            {
                method.IsPublic = true;
            }
        }

        foreach (var field in type.Fields)
        {
            if (!field.IsPublic && !field.Name.Contains('<') && !eventNames.Contains(field.Name))
            {
                field.IsPublic = true;
            }
        }

        foreach (var nested in type.NestedTypes)
        {
            PublicizeType(nested);
        }
    }
}
