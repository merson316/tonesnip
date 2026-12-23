using ToneSnip.Windows.Display;
using Vortice.DXGI;
using Xunit;

namespace ToneSnip.Windows.Tests;

public class OutputEnumeratorTests
{
    /// <summary>Every monitor DXGI has on the desktop is listed, whichever adapter it is on. A machine without a graphics
    /// card has its virtual monitors on an adapter marked as software, which used to be skipped. Without a desktop, both
    /// lists are empty.</summary>
    [Fact]
    public void Every_monitor_on_the_desktop_is_listed_also_on_a_software_adapter()
    {
        var expected = new List<string>();
        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1 adapter).Success; a++)
        {
            using IDXGIAdapter1 owned = adapter;
            for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput output).Success; o++)
            {
                using IDXGIOutput ownedOutput = output;
                using IDXGIOutput6? out6 = output.QueryInterfaceOrNull<IDXGIOutput6>();
                if (out6 != null && out6.Description1.AttachedToDesktop) expected.Add(out6.Description1.DeviceName);
            }
        }

        List<OutputHandle> listed = OutputEnumerator.Enumerate(new Dictionary<string, DisplayInfo>(), _ => { });

        Assert.Equal(expected, listed.Select(l => l.DeviceName));
    }
}
