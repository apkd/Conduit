#nullable enable

using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;

/// <summary>Builds the image of an assembly, so that tests can load it like a compiled one.</summary>
static class EmittedAssembly
{
    internal static byte[] Build(string name, Action<ModuleBuilder> define)
    {
#if ENABLE_CORECLR
        var assembly = new PersistedAssemblyBuilder(new(name), typeof(object).Assembly);
        Conduit.PrivateAccess.Enable(assembly, typeof(EmittedAssembly).Assembly); // the server does this too
        define(assembly.DefineDynamicModule(name));
        using var image = new MemoryStream();
        assembly.Save(image);
        return image.ToArray();
#else
        var fileName = name + ".dll";
        var directory = Path.GetTempPath();
        var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new(name), AssemblyBuilderAccess.RunAndSave, directory);
        define(assembly.DefineDynamicModule(name, fileName));
        assembly.Save(fileName);
        var path = Path.Combine(directory, fileName);
        try
        {
            return File.ReadAllBytes(path);
        }
        finally
        {
            File.Delete(path);
        }
#endif
    }
}
