// Defines the IgnoresAccessChecksToAttribute class required to use publicized assemblies
// at runtime. Define it only if the project is built by Pulsar, because Krafs.Publicizer
// provides this already when the project is built directly in an IDE or by msbuild.
#if !LOCAL_BUILD

namespace System.Runtime.CompilerServices;

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class IgnoresAccessChecksToAttribute : Attribute
{
    public IgnoresAccessChecksToAttribute(string assemblyName)
    {
        AssemblyName = assemblyName;
    }

    public string AssemblyName { get; }
}

#endif
