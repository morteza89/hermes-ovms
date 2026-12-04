using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace HermesOvms.Installer;

[SupportedOSPlatform("windows")]
public sealed class WindowsInventory : IMachineInventory
{
    public static IReadOnlyList<(string Kind,string Name,string Vendor)> ComputeDevices()
    {
        dynamic locator=Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator",true)!)!;
        dynamic services=locator.ConnectServer(".",@"root\cimv2");
        var result=new List<(string,string,string)>();
        foreach(dynamic row in services.ExecQuery("SELECT Name, Manufacturer FROM Win32_Processor"))
            result.Add(("CPU",(string?)row.Name??"unknown",(string?)row.Manufacturer??"unknown"));
        try
        {
            foreach(dynamic row in services.ExecQuery("SELECT Name, Manufacturer FROM Win32_PnPEntity WHERE PNPClass='ComputeAccelerator' OR PNPClass='NeuralProcessor'"))
                result.Add(("Accelerator",(string?)row.Name??"unknown",(string?)row.Manufacturer??"unknown"));
        }
        catch(COMException){result.Add(("Accelerator inventory","WMI unavailable; use OpenVINO enumeration","unknown"));}
        return result;
    }
    public Machine Read()
    {
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
        dynamic services = locator.ConnectServer(".", @"root\cimv2");
        bool? client = null;
        foreach (dynamic row in services.ExecQuery("SELECT ProductType FROM Win32_OperatingSystem"))
            client = Convert.ToInt32(row.ProductType) == 1;

        var adapters = new List<Adapter>();
        foreach (dynamic row in services.ExecQuery("SELECT PNPDeviceID, DriverVersion FROM Win32_VideoController"))
        {
            string id = (string?)row.PNPDeviceID ?? "";
            var parts = id.Split('\\');
            if (parts.Length >= 2) adapters.Add(new Adapter(parts[0] + "\\" + parts[1], (string?)row.DriverVersion ?? ""));
        }
        return new Machine(client ?? throw new InvalidOperationException("Windows product type unavailable."),
            Environment.OSVersion.Version, RuntimeInformation.OSArchitecture, adapters);
    }
}