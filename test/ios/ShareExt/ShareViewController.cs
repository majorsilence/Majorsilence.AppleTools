using Foundation;
using UIKit;

namespace ShareExt;

[Register("ShareViewController")]
public class ShareViewController : UIViewController
{
    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.SystemBlue;
        Console.WriteLine("IBTEST share extension loaded");
    }
}
