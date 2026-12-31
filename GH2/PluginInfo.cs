using System.Runtime.InteropServices;

// Grasshopper 2 uses the assembly Guid as the plug-in id. It must differ from the Grasshopper 1 plug-in.
[assembly: Guid("51EA1589-C3BF-47CE-BD9F-CD0E67F9F393")]

namespace AutoNameInput.GH2;

public sealed class PluginInfo : Grasshopper2.Framework.Plugin
{
    public override string Name => "Auto Name Input";
    public override string Author => "pcdunham";
}
