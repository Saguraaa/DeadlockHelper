namespace DLAssistant.Core;

public enum ScreenRatio { Auto, Ratio16x9, Ratio16x10 }

public static class ScreenRatios
{
    public static string Describe(int width, int height) => Detect(width, height) switch
    {
        ScreenRatio.Ratio16x9 => "16:9",
        ScreenRatio.Ratio16x10 => "16:10",
        _ => "其他"
    };

    public static ScreenRatio Detect(int width, int height)
    {
        if (width <= 0 || height <= 0) return ScreenRatio.Auto;
        if (width * 9L == height * 16L) return ScreenRatio.Ratio16x9;
        if (width * 10L == height * 16L) return ScreenRatio.Ratio16x10;
        return ScreenRatio.Auto;
    }

    public static bool Supports(int width, int height) =>
        (width, height) is (1920, 1080) or (2560, 1440) or (1920, 1200) or (2560, 1600);

    public static void Validate(int width, int height, ScreenRatio ratio)
    {
        if (!Enum.IsDefined(ratio)) throw new ArgumentOutOfRangeException(nameof(ratio));
        if (!Supports(width, height))
            throw new ArgumentException("请使用 1920×1080、2560×1440、1920×1200 或 2560×1600。");
        if (ratio == ScreenRatio.Ratio16x10 && Detect(width, height) != ratio)
            throw new ArgumentException("当前窗口为 16:9，请将画面比例设为自动或 16:9。");
    }
}
