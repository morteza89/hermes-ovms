namespace HermesOvms.Setup;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new GuidedSetupForm(consent => new GuidedSetupEngine(GuidedSetupDefaults.Create(consent))));
    }
}
