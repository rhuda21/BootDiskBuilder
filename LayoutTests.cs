using System;
using System.IO;
using System.Reflection;

// Run against the compiled application without mounting ISO files.
class LayoutTests
{
    static int Main()
    {
        string root = Path.Combine(Path.GetTempPath(), "BootDiskLayoutTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assembly app = Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BootDiskBuilder.exe"));
            Type inspector = app.GetType("BootDiskBuilder.Inspector", true);
            Type model = app.GetType("BootDiskBuilder.IsoInfo", true);
            MethodInfo inspect = inspector.GetMethod("InspectExtended", BindingFlags.NonPublic | BindingFlags.Static);
            Check(inspect, model, root, "");
            Touch(root, "arch/x86_64/airootfs.sfs");
            Check(inspect, model, root, ""); // kernel and initrd are required
            Touch(root, "arch/boot/x86_64/vmlinuz-linux");
            Touch(root, "arch/boot/x86_64/initramfs-linux.img");
            Check(inspect, model, root, "archiso");
            string miso = Path.Combine(root, "miso");
            Touch(miso, "manjaro/x86_64/rootfs.sfs");
            Touch(miso, "boot/vmlinuz-x86_64");
            Touch(miso, "boot/initramfs-x86_64.img");
            Check(inspect, model, miso, "miso");
            string fedora = Path.Combine(root, "fedora");
            Touch(fedora, "LiveOS/squashfs.img");
            Touch(fedora, "images/pxeboot/vmlinuz");
            Check(inspect, model, fedora, "");
            Touch(fedora, "images/pxeboot/initrd.img");
            Check(inspect, model, fedora, "dracut");
            Console.WriteLine("Layout detection tests passed.");
            return 0;
        }
        finally { Directory.Delete(root, true); }
    }

    static void Touch(string root, string relative)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, "");
    }

    static void Check(MethodInfo inspect, Type model, string root, string expected)
    {
        object info = Activator.CreateInstance(model);
        bool found = (bool)inspect.Invoke(null, new object[] { root, info });
        string layout = (string)model.GetField("Layout").GetValue(info);
        if (found != (expected.Length > 0) || layout != expected)
            throw new Exception("Expected " + expected + ", got " + layout);
    }
}
