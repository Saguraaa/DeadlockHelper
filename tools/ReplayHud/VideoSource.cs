using System.Text.Json;
using DLAssistant.Core;
using DLAssistant.Vision;
using OpenCvSharp;

internal static class VideoSource
{
    private const int Hz = 5;

    private static string LocalVideo(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\") || full.AsSpan(2).Contains(':') ||
            new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network)
            throw new ArgumentException("Select a local video file.");
        for (FileSystemInfo? item = new FileInfo(full); item != null;
             item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent)
        {
            if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Missing file or linked path: {item.FullName}");
        }
        return full;
    }

    private static string Destination(string root, string path)
    {
        string recordings = Path.Combine(root, "artifacts", "recordings");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string leaf = Path.GetFileName(full);
        if (!string.Equals(Path.GetDirectoryName(full), recordings, StringComparison.OrdinalIgnoreCase)
            || leaf.Length == 0 || leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || leaf.EndsWith('.') || leaf.EndsWith(' '))
            throw new ArgumentException("Output must be a new folder directly under artifacts/recordings.");
        foreach (string parent in new[] { Path.Combine(root, "artifacts"), recordings })
        {
            Directory.CreateDirectory(parent);
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Linked output directory: {parent}");
        }
        if (Path.Exists(full)) throw new IOException($"Output already exists: {full}");
        return full;
    }

    public static void Run(string[] args)
    {
        int limit = int.MaxValue;
        if (args.Length is < 3 or > 4 || args[0] != "--video" ||
            (args.Length == 4 && (!int.TryParse(args[3], out limit) || limit < 1)))
            throw new ArgumentException("Usage: --video <file> <outputDirectory> [maxSeconds]");

        string root = ClientLayout.Root;
        ClientLayout.RequireTemplates(root);
        string input = LocalVideo(args[1]);
        string dest = Destination(root, args[2]);
        Environment.SetEnvironmentVariable("OPENCV_FFMPEG_CAPTURE_OPTIONS", "protocol_whitelist;file");
        using var cap = new VideoCapture(input, VideoCaptureAPIs.FFMPEG);
        if (!cap.IsOpened() || !double.IsFinite(cap.Fps) || cap.Fps < Hz ||
            !LiveHud.Supports(cap.FrameWidth, cap.FrameHeight))
            throw new InvalidDataException("Expected 1920x1080, 2560x1440, 1920x1200 or 2560x1600 constant-frame-rate video at 5 fps or higher.");
        using var image = new Mat();
        using var normalized = new Mat();
        if (!cap.Read(image) || image.Empty())
            throw new InvalidDataException("Cannot decode the first video frame. Check the file and codec.");
        using var vision = new ClientHud(Path.Combine(root, "artifacts", "templates"));

        // Publish a complete directory once. A failed or interrupted run never
        // overwrites another recording, even with simultaneous imports.
        string work = Path.Combine(Path.GetDirectoryName(dest)!, $".partial-{Guid.NewGuid():N}");
        foreach (string child in new[] { "headers", "preview", "minimap" })
            Directory.CreateDirectory(Path.Combine(work, child));

        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        double fps = cap.Fps;
        int frame = 0, sample = 0;
        double expected = cap.FrameCount;
        bool known = double.IsFinite(expected) && expected > 0;
        string total = known ? Math.Ceiling(Math.Min(limit, expected / fps) * Hz).ToString("0") : "?";
        using (var log = File.CreateText(Path.Combine(work, "hud.jsonl")))
        {
            do
            {
                // The initial Read above has already retrieved frame zero.
                // frame 是原视频帧号，sample 是 5 Hz 采样序号。向下取整可避免选到采样时刻之后的画面。
                if (sample < (long)limit * Hz && frame == Math.Floor(sample * fps / Hz + 1e-7))
                {
                    if ((frame != 0 && !cap.Retrieve(image)) || image.Empty() ||
                        image.Width != cap.FrameWidth || image.Height != cap.FrameHeight || image.Type() != MatType.CV_8UC3)
                        throw new InvalidDataException($"Invalid video frame at {frame}.");
                    Mat current = image;
                    if (image.Width != 1920 || image.Height != 1080)
                    {
                        LiveHud.Normalize(image, normalized);
                        current = normalized;
                    }
                    var hud = vision.Read(current, sample / (double)Hz, frame);
                    SaveImages(work, current, image, hud, sample);
                    log.WriteLine(JsonSerializer.Serialize(hud, options));
                    if (++sample % 50 == 0 && sample < (long)limit * Hz)
                        Console.WriteLine($"Samples {sample}/{total}");
                }
                frame++;
            }
            while (frame < fps * limit && cap.Grab());
        }
        // Container counts are occasionally one frame high from duration rounding.
        if (known && frame < Math.Min(expected, fps * limit) - 1)
            throw new InvalidDataException($"Video ended early at frame {frame} of {expected}.");
        Directory.Move(work, dest);
        Console.WriteLine($"Samples {sample}/{sample}");
    }

    private static void SaveImages(string work, Mat image, Mat original, Reading hud, int sample)
    {
        void Save(Mat roi, string kind, string name)
        {
            string path = Path.Combine(work, kind, name);
            if (!Cv2.ImWrite(path, roi)) throw new IOException($"Cannot save {path}");
        }

        using var minimap = new Mat(image, new Rect(1496, 645, 405, 405));
        Save(minimap, "minimap", $"{sample:D5}.png");
        if (hud.Players.Skip(6).Any(p => p.Alive == true && p.Bar == null))
        {
            using var top = image.RowRange(0, 135);
            Save(top, "headers", $"{sample}.png");
        }
        if (sample % Hz == 0)
        {
            using var preview = new Mat();
            // The 16:10 recognition canvas contains HUD regions only. Preview
            // the actual video, preserving its aspect ratio and any black bars.
            bool tall = original.Width * 10 == original.Height * 16;
            Cv2.Resize(tall ? original : image, preview, new Size(960, tall ? 600 : 540),
                interpolation: InterpolationFlags.Area);
            Save(preview, "preview", $"{sample / Hz}.jpg");
        }
    }
}
