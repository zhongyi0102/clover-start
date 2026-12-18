using System;
using System.IO;
using System.Reflection;

namespace Clover
{
    /// <summary>Allowlisted assemblies are loaded only from this executable's resources.</summary>
    static class UiDependencies
    {
        static readonly object gate = new object();
        static bool initialized;
        internal static void Ensure()
        {
            lock (gate)
            {
                if (initialized) return;
                AppDomain.CurrentDomain.AssemblyResolve += Resolve;
                initialized = true;
            }
        }
        static Assembly Resolve(object sender, ResolveEventArgs e)
        {
            AssemblyName requested = new AssemblyName(e.Name);
            string name = requested.Name;
            if (name != "Wpf.Ui" && name != "Wpf.Ui.Abstractions" && name != "System.Memory"
                && name != "System.Buffers" && name != "System.Numerics.Vectors"
                && name != "System.Runtime.CompilerServices.Unsafe") return null;
            lock (gate)
            {
                foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
                    if (loaded.GetName().FullName == requested.FullName) return loaded;
                using (Stream stream = typeof(UiDependencies).Assembly.GetManifestResourceStream("CloverStart.Dependencies." + name + ".dll"))
                {
                    if (stream == null) return null;
                    using (MemoryStream bytes = new MemoryStream())
                    {
                        stream.CopyTo(bytes);
                        Assembly result = Assembly.Load(bytes.ToArray());
                        if (result.GetName().FullName != requested.FullName)
                            throw new FileLoadException("Embedded UI dependency identity mismatch: " + requested.FullName);
                        return result;
                    }
                }
            }
        }
    }
}
