namespace Awc.Protocol;

/// <summary>Chooses the screen mode that suits a device, whatever its size and shape.</summary>
public static class ScreenShape
{
    /// <summary>
    /// The mode in the device's orientation with the closest shape and, among similar shapes, the closest
    /// pixel count. Shape counts ten times as much: black bars cost more than a little scaling. Null if no
    /// mode has that orientation.
    /// </summary>
    public static (int Width, int Height)? Pick(IEnumerable<(int Width, int Height)> modes, ClientScreen device)
    {
        if (device.Width <= 0 || device.Height <= 0) return null;
        double aspect = (double)device.Width / device.Height, pixels = (double)device.Width * device.Height;
        return modes.Where(m => m.Width > 0 && m.Height > 0 && (m.Height > m.Width) == device.IsPortrait)
            .Select(m => ((int Width, int Height)?)m)
            .MinBy(m => 10 * Math.Abs(Math.Log((double)m!.Value.Width / m.Value.Height / aspect))
                        + Math.Abs(Math.Log((double)m.Value.Width * m.Value.Height / pixels)));
    }
}
