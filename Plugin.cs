using System.IO;
using HarmonyLib;
using VRage.FileSystem;
using VRage.Plugins;

namespace SE1.BlackwellFix
{
    public class Plugin : IPlugin
    {
        public void Init(object gameInstance)
        {
            FoliageFix.Apply(new Harmony("SE1.BlackwellFix"), Path.Combine(MyFileSystem.ContentPath, "Shaders"));
        }

        public void Update()
        {
        }

        public void Dispose()
        {
        }
    }
}
