using System;
using System.IO;
using System.Reflection;

namespace SalsaNOW
{
    internal static class EmbeddedAssemblies
    {
        public static void Register()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                try
                {
                    string name = new AssemblyName(args.Name).Name;
                    if (!string.Equals(name, "Newtonsoft.Json", StringComparison.OrdinalIgnoreCase))
                        return null;

                    Assembly asm = Assembly.GetExecutingAssembly();
                    using (Stream stream = asm.GetManifestResourceStream("Newtonsoft.Json.dll"))
                    {
                        if (stream == null) return null;
                        byte[] data = new byte[stream.Length];
                        int read = 0;
                        while (read < data.Length)
                        {
                            int n = stream.Read(data, read, data.Length - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        return Assembly.Load(data);
                    }
                }
                catch { return null; }
            };
        }
    }
}
