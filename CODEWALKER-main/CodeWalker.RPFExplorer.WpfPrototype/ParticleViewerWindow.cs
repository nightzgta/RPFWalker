using System;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class ParticleViewerWindow : StructuredViewerWindow
    {
        public ParticleViewerWindow(string path, string name, Func<string, Task> save = null,
            string archive = null, string entry = null)
            : base(path, name, save, archive, entry)
        {
            ConfigureParticleWorkspace();
        }
    }
}
