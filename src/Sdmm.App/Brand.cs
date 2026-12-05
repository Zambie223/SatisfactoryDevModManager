using Sdmm.Core;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sdmm.App;

/// <summary>
/// The app's name and icons. Windows bind to <see cref="Current"/>. The exe's own file icon is set in the project file.
/// </summary>
public sealed class Brand
{
    public static Brand Current { get; } = new();

    public string Name => Product.Name;
    public string Short => Product.Short;
    public string CheckUpdatesText => $"Check for {Short} updates";
    public ImageSource Icon { get; } = Load("sdmm.ico");
    public ImageSource Logo { get; } = Load("sdmm-256.png");

    private static ImageSource Load(string asset)
    {
        var frame = BitmapFrame.Create(new Uri($"pack://application:,,,/Assets/{asset}"));
        frame.Freeze();
        return frame;
    }
}
