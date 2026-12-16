using System.Runtime.InteropServices;
using Mono.Cecil;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: VostokReferencePreparation <output-directory> <game-assembly> [...]");
    return 1;
}

string outputDirectory = Path.GetFullPath(args[0]);
Directory.CreateDirectory(outputDirectory);

using var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1])));
resolver.AddSearchDirectory(RuntimeEnvironment.GetRuntimeDirectory());

foreach (string input in args[1..])
{
    string output = Path.Combine(outputDirectory, Path.GetFileName(input));
    if (string.Equals(Path.GetFullPath(input), output, StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine($"Reference output would overwrite the game assembly: {input}");
        return 1;
    }

    using var assembly = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { AssemblyResolver = resolver });
    foreach (var type in assembly.MainModule.GetTypes())
    {
        if (!type.IsNested)
        {
            type.IsPublic = true;
        }
        else if (!type.IsNestedFamily && !type.IsNestedFamilyOrAssembly)
        {
            type.IsNestedPublic = true;
        }

        // A public backing field can collide with an event or property of the same name.
        foreach (var field in type.Fields)
        {
            if (!type.Events.Any(evt => evt.Name == field.Name) &&
                !type.Properties.Any(property => property.Name == field.Name))
            {
                field.IsPublic = true;
            }
        }

        // Preserve protected virtual methods so that existing overrides can compile.
        foreach (var method in type.Methods)
        {
            if (!method.IsVirtual || (!method.IsFamily && !method.IsFamilyOrAssembly))
            {
                method.IsPublic = true;
            }
        }
    }

    string staged = $"{output}.{Guid.NewGuid():N}.tmp";
    try
    {
        if ((assembly.MainModule.Attributes & ModuleAttributes.ILOnly) == 0)
            assembly.MainModule.Attributes |= ModuleAttributes.ILOnly;
        assembly.Write(staged);
        File.Move(staged, output, overwrite: true);
    }
    finally
    {
        File.Delete(staged);
    }
}

return 0;
