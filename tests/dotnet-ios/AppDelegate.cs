namespace TemplateTestIos;

// The window belongs to SceneDelegate: apps built with the iOS 27 SDK must use the scene lifecycle (MT7199).
[Register("AppDelegate")]
public class AppDelegate : UIApplicationDelegate
{
    public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions) => true;
}
