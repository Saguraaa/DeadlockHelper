using OpenCvSharp;

namespace DLAssistant.Vision;

/// <summary>Pixel-only, single-frame measurements for the default 16:9 HUD.</summary>
public sealed class HudReader
{
    // Work in a common pixel grid. Resize only the top strip on larger frames.
    private static Mat Header(Mat frame)
    {
        if (frame.Empty() || frame.Type() != MatType.CV_8UC3 ||
            frame.Height < 480 || Math.Abs(frame.Width * 9 - frame.Height * 16) > 20)
            return new Mat();
        if (frame.Width == 854 && frame.Height == 480)
            return new Mat(frame, new Rect(0, 0, 854, 60));
        using var top = new Mat(frame, new Rect(0, 0, frame.Width, (int)Math.Ceiling(frame.Height / 8.0)));
        var result = new Mat();
        Cv2.Resize(top, result, new Size(854, 60), interpolation: InterpolationFlags.Area);
        return result;
    }

    // At 480p the sixth numeric field rounds a pixel left of the portrait.
    private static int Center(int slot) =>
        (slot < 6 ? 166 : 491) + 39 * (slot % 6);

    private static double Gray(Vec3b p) =>
        Math.Round(.114 * p.Item0 + .587 * p.Item1 + .299 * p.Item2);

    public string? Clock(Mat frame, Mat? original = null)
    {
        var source = original ?? frame;
        if (source.Width == 1920 && source.Height == 1080) return NativeClock.Read(source);
        using var h = Header(frame);
        if (h.Empty()) return null;
        int dy=TopStrip.Shift(h), row=9+dy;
        // At some native HUD scales the four rows of digit strokes land one
        // pixel higher. Align the entire field (including its length probe)
        // by edge contrast before matching.
        double upper = StrokeContrast(h, row - 1);
        bool raised = upper >= 80 && upper > StrokeContrast(h, row + 3) + 25;
        if (raised) row--;
        double delta = 0;
        for (int y = row; y < row+4; y++)
            for (int x = 418; x <= 420; x++)
                delta += Gray(h.At<Vec3b>(y, x)) - Gray(h.At<Vec3b>(y, 416));
        bool longer = delta / 12 > 55;
        int first = longer ? 3 : 0;
        int last = longer ? 6 : 2;
        int value = 0;
        Span<double> buf = stackalloc double[24];
        for (int k = first; k <= last; k++)
        {
            // In a small m:ss field the hollow centre of a zero can vanish
            // after downsampling and match a six. Check the larger source.
            if (raised && k == 0 && ClosedZero(original ?? frame, dy)) continue;
            var (a, b, templates) = ClockDigits[k];
            int n = 0;
            for (int y = row; y < row+4; y++)
                for (int x = 416 + a; x < 416 + b; x++)
                {
                    double v = Gray(h.At<Vec3b>(y, x));
                    // With the shorter label, the bottom stroke can straddle
                    // rows. Use the same fractional offset for all digits.
                    buf[n++] = raised && !longer ? .7*v + .3*Gray(h.At<Vec3b>(y+1,x)) : v;
                }
            int d = Match(buf[..n], templates, 27, .80, .05, out double score);
            // Wider native mm:ss labels can move the final digit by one
            // column. Only replace weak evidence with a clear match.
            if (raised && k == 6 && (d < 0 || score < .85))
            {
                n = 0;
                for (int y = row; y < row+4; y++)
                    for (int x = 417 + a; x < 417 + b; x++)
                        buf[n++] = Gray(h.At<Vec3b>(y, x));
                int shifted = Match(buf[..n], templates, 27, .92, .12);
                if (shifted >= 0) d = shifted;
            }
            if (d < 0) return null;
            value = value * 10 + d;
        }
        return $"{value / 100}:{value % 100:00}";
    }

    private static bool ClosedZero(Mat source, int dy)
    {
        if (source.Width != 1920 || source.Height != 1080 || source.Type()!=MatType.CV_8UC3) return false;
        int y = 21 + (dy == 0 ? 0 : 9);
        double Luma(int x, int row) => Gray(source.At<Vec3b>(row,x));
        for (int x = 947; x <= 949; x++)
        {
            // Require a tall, uninterrupted dark hole, bright sides over its
            // full height, and closed top/bottom. A 6, 8 or 9 has a crossbar.
            double edge = Math.Min(Luma(x,y-2), Luma(x,y+5));
            double hole = 0;
            for (int row = y; row < y+4; row++)
            {
                edge = Math.Min(edge, Math.Min(Luma(x-3,row), Luma(x+3,row)));
                hole = Math.Max(hole, Luma(x,row));
            }
            if (edge >= 175 && edge - hole >= 80) return true;
        }
        return false;
    }

    private static double StrokeContrast(Mat header, int y)
    {
        double min = 255, max = 0;
        for (int x = 417; x <= 436; x++)
        {
            double gray = Gray(header.At<Vec3b>(y, x));
            min = Math.Min(min, gray);
            max = Math.Max(max, gray);
        }
        return max - min;
    }

    public string? Souls(Mat frame, int slot)
    {
        using var h = Header(frame);
        if (h.Empty() || (uint)slot >= 12) return null;
        int x0 = Center(slot) - 6, y0 = 45 + TopStrip.Shift(h);
        double b = 0, g = 0, r = 0;
        for (int x = x0; x < x0 + 12; x++)
            for (int y = y0 - 2; y <= y0 + 5; y += 7)
            {
                var p = h.At<Vec3b>(y, x);
                b += p.Item0 / 24.0;
                g += p.Item1 / 24.0;
                r += p.Item2 / 24.0;
            }
        int polarity;
        if (r > 175 && g > 70 && b < 48) polarity = -1;
        else if (b > 146 && r < 96 && g < 150) polarity = 1;
        else if (b > 145 && g > 170 && r < 150) polarity = -1;
        else return null;
        Span<double> buf = stackalloc double[48];
        int n = 0;
        for (int y = y0; y < y0 + 4; y++)
            for (int x = x0; x < x0 + 12; x++)
                buf[n++] = polarity * Gray(h.At<Vec3b>(y, x));
        int key = Match(buf, Amounts, 14, .965, .04);
        return (uint)key < AmountLabels.Length ? AmountLabels[key] : null;
    }

    public double? Health(Mat frame, int slot)
    {
        using var h = Header(frame);
        if (h.Empty() || (uint)slot >= 12) return null;
        int x0 = Center(slot), dy = TopStrip.Shift(h);
        int filled = 0, gaps = 0;
        for (int i = 0; i < 20; i++)
        {
            int offset = (int)Math.Round(12.1 + .1 * i);
            int cx = x0 + (slot < 6 ? -offset : offset);
            bool hit = false;
            for (int x = cx - 1; x <= cx + 1; x++)
            {
                var p = h.At<Vec3b>(32 - i + dy, x);
                hit |= slot < 6
                    ? Math.Min(p.Item0, Math.Min(p.Item1, p.Item2)) > 150
                    : p.Item2 > 155 && p.Item2 - Math.Max(p.Item0, p.Item1) > 115;
            }
            if (hit) { filled = i + 1; gaps = 0; }
            else if (++gaps == 2) break;
        }
        return filled < 3 ? null : filled / 20.0;
    }

    public int? Respawn(Mat frame, int slot)
    {
        using var h = Header(frame);
        if (h.Empty() || (uint)slot >= 12) return null;
        // Align to the 2-pixel chroma sampling grid of the 480p reference.
        int cx = Center(slot) - (slot < 6 ? 1 : 0) - slot % 2;
        int y0 = 22 + TopStrip.Shift(h);
        int red = 0, sides = 0, green = 0;
        Span<double> digit = stackalloc double[50];
        for (int y = y0; y < y0 + 10; y++)
            for (int x = cx - 8; x < cx + 8; x++)
            {
                var p = h.At<Vec3b>(y, x);
                green += p.Item1;
                if (p.Item2 - Math.Max(p.Item0, p.Item1) > 90)
                {
                    red++;
                    if (x < cx - 4 || x >= cx + 4) sides++;
                }
            }
        if (red < 12 || green > 160 * 57) return null;
        int result = 0;
        bool single = sides < 12;
        for (int k = single ? 0 : 1; k <= (single ? 0 : 2); k++)
        {
            int n = 0;
            int start = cx + (k == 0 ? -5 : k == 1 ? -8 : 0);
            for (int y = y0; y < y0 + 10; y += 2)
                for (int x = start; x < start + (single ? 10 : 8); x++)
                {
                    var p = h.At<Vec3b>(y, x);
                    var q = h.At<Vec3b>(y + 1, x);
                    digit[n++] = .5 * (p.Item2 + q.Item2) - .25 * (p.Item1 + q.Item1);
                }
            int d = Match(digit[..n], DeathDigits[k], 25, .77, .033);
            if (d < 0) return null;
            result = result * 10 + d;
        }
        return result;
    }

    // Match by normalized cross-correlation. Reject low texture, poor fit and
    // ambiguous runner-up labels, including unlabeled amount silhouettes.
    private static int Match(Span<double> input, Glyph[] bank, double minStd, double minScore, double margin) =>
        Match(input, bank, minStd, minScore, margin, out _);

    private static int Match(Span<double> input, Glyph[] bank, double minStd, double minScore, double margin,
                             out double confidence)
    {
        confidence = -1;
        if (Normalize(input) < minStd) return -1;
        int label = -1;
        double best = -1, second = -1;
        foreach (var glyph in bank)
        {
            double score = 0;
            for (int i = 0; i < input.Length; i++) score += input[i] * glyph.Values[i];
            if (score > best)
            {
                if (label != glyph.Label) second = best;
                label = glyph.Label;
                best = score;
            }
            else if (glyph.Label != label) second = Math.Max(second, score);
        }
        confidence = best;
        return best >= minScore && best - second >= margin ? label : -1;
    }

    private static double Normalize(Span<double> a)
    {
        double mean = 0, norm = 0;
        foreach (var x in a) mean += x / a.Length;
        for (int i = 0; i < a.Length; i++)
        {
            a[i] -= mean;
            norm += a[i] * a[i];
        }
        if (norm <= 0) return 0;
        double length = Math.Sqrt(norm);
        for (int i = 0; i < a.Length; i++) a[i] /= length;
        return length / Math.Sqrt(a.Length);
    }

    private sealed record Glyph(int Label, double[] Values);

    // One hex nibble per pixel, row major. Templates are quantized cluster
    // means of 480p HUD crops. Each row contains variants of the same digit.
    private static Glyph[] Bank(int first, params string[] rows) =>
        rows.SelectMany((row, i) => row.Split(' ').Select(s =>
        {
            double[] a = s.Select(c => (double)Convert.ToInt32(c.ToString(), 16)).ToArray();
            Normalize(a);
            return new Glyph(first + i, a);
        })).ToArray();

    // m:ss and mm:ss use different horizontal alignment. The tens of minutes
    // bank contains 1–3 only. Seconds tens likewise contain only 0–5.
    private static readonly (int Left, int Right, Glyph[] Bank)[] ClockDigits =
    [
        (3, 9, Bank(0,
            "37bb763b76c93a97b535ab69 35bba637b49b37c5b8348b87 27cb854b75ca3b96a635ab77 34aba637c4aa36c6a8448b97",
            "449d75448d77546c8645aca9 46bb4646bc4a45ac4746cc68 47cb4746ba5a449b5637cb8a 46cb6645cb69449b6735cb78",
            "44abb74456c9449c8546bca9 37ab963449a935ba5539ca99 459ad74467d9448b8645bc88 45abb74457aa349d8536bba9",
            "348cc7335ac94678b8459b98 26ac96248b8a3779a637bb99 35ac95248ca9477aa636ab89 348bc7346ab93589c8359ca9",
            "439b7447bb6749bdc64458b9 dddddd666666666666666666 448d7547bb874abcb6445a87 439c8546cc774acba6445a77",
            "28bb7629ca6a2889b524ab78 34bba635ca9835a8b8348b98 34aba635cb783599b8348b97 27cb8529d87a2899a625aa78",
            "36ba833abba63b96b7359a86 38ab733aa9a73b86c6359b78 37ba943ba9973ba6b535aa77 27ba842ac9a72ba6b5369888",
            "47bbc8448ab844ad96446b57 59bca6359b8936dc6634a749 3abba637bb7a36cc67347748 47bcb8447ba844ae96447a57",
            "34aaa634aba836b9a835ab98 29aa9428aa8929bb9528aa87 27aa8528ba9829a9a527ba77 35aaa634b9b936c8b7359a97",
            "29aa942a98c827a9b525ab76 5caa636b5ba838ac7327b848 389a943a88d837aac436aa77 29aa852999b928aaa5249b87")),
        (9, 14, Bank(0,
            "46ba3bd55b4c57b66787 36bb5ac46b4b57a849a4 4aa85a82b97a4b957b72 37ba6ab45b5b67b659a4",
            "56da3a699363aa397ab7 59d4578c4936b488ab95 55ca395ba363aa498bb7 59d5388c5646c689ab84",
            "47ab8833a835b948aba7 58bb3627b738b698aa94 48ba7615b939b479ab86 56ab7933b944c9488ca6",
            "459c8a27c8355bb777b6 37ba642ab9557ba79b84 48bb254aa4667ca89a93 34ac7926c8566b988ab6",
            "527c5969b65bbc983596 35ba379a938bbc7547a4 ddddd777775555555555 36ab579da49b9b653477",
            "36ba58bba4477c954895 37ca59ab943769a759b4 5ba649ca66586c956a72 ddddd555556666666666")),
        (13, 19, Bank(0,
            "dddddd555555666666666666 8aaa53ab5b83ab6b8377a843 57ba927996d39a96c3669b72 5aaa646c5b846c6c8468b953",
            "89d64497c844a5c94488ba64 49e84558c85566d95579cb65 99d644a8b84466c94499ba64 75c92486ab34b79c5587cb74",
            "88bc53957c6386c94389ba64 75bbb37468b3a69b6376bc94 59bc64468c7467ca548aba74 cccddd777666655555666666",
            "87ad63949c73678b6399ba63 78ac63748d73b78c6378ba63 48bc64369c74689b7489ba74 78d744b7c744a5b8446abb64",
            "58c9447aba44abbb5456a954 46bc6448ac648bbc84657a74 85ab5387ac63babc74656964 78d744b7c744b5b8446abb64",
            "89ba43abba436a8b73869953 4aca535cba536a8c8477a964 78d744b7c744b5b8446abb64 89ba539baa43a98c73669953",
            "7bb943ac9943aa7c6368a853 79ba529bab629a7a93779952 49ca644cab737a79a368aa63 68d84498c844a8ca5458a954",
            "aacb6497ab4459ca4487a544 6abc7448ab5469da5477b544 7ba8449b9a44ba6d636aa744 99bb6488ab53a9ca4376a543",
            "99aa62a9ab626a9b6288a943 4aab7349ac737b9c7367a953 89aa62999b62ba9b6267a942 559a9366bbb3a9a9a266b952",
            "4aab734a8c936a9c9357a953 8aa943a98c538aac6369a743 999b619a8b92598b92889a52 89aa62899c72a99b8277a952")),
        (0, 6, Bank(1,
            "556ad75569e65556d8556aca 557da5556cb6556bb6558cc8 556bd65558d65557d7556bca 556ad75559d75558c8556bda",
            "4458cc4568bc4569ca4569ba 546abc45568c545ac8447cba dddddd566666666666666666 448bc94555ba447ca745acb8",
            "455abc5546bc44788c446aba 555acb4556bb44689c446bcb 555acc5556bb54689c446bca 555acb4556bb44689c446bcb")),
        (5, 10, Bank(0,
            "a5b97a971b6883c83895 34ca83893c4895c849a6 ddddd555556666666666 1aba54b48a4c5a866b87",
            "b6aa2b68a2737a398a98 55cb454ab3638b497bb8 a5ba2c88a2647a399988 58d6466c6635b738ab98",
            "ddddd666666666666666 35aaa4249a54ab599ba9 b59aaa327a5399388a98 c57a6a24c951896a9977",
            "c48b9c24a96448a85997 439b9327ba6469b87aa9 96ac5818c8355b867b97 36aba127a9546aa99a99",
            "526c844ab767bbb83498 739c488bb579bc863586 a24c7a59a767bba83287 34ac538ba66acb863696",
            "25ca737c975588b849a7 94c86b7ea9558a865554 c5bb4b6aa55277b77766 36ca725db635a8b76987",
            "67a92ac8a44d57a54a93 a2a87b8b7948a1b82796 33ba847d9947b5a748a7 18ba44caa64b77856a96",
            "57aba448c864cb694983 b8aa9b46b763bb592872 59bb826bb738d9545a56 89ab8959b746d8374a24",
            "aaa9567ab97899676543 a4b6ab2a983667d66a75 f7a86c387745a7698655 25ba814b9947a9987987",
            "a7899b975c3398d726a4 2a9b63b6aa299b955a84 35aa93797c44aac738a6 898b49a5a9289c854a82")),
        (11, 16, Bank(0,
            "4aaa39a2b76b3b767a84 46ba69b53b3a76b749b4 3aa959a2aa6a3b967974 66665cccce6666566655",
            "55ba2a6aa3539a498bb7 49d4587c4745c577ab95 59d5488c4455c558ab97 067666bdcc389aa66666",
            "499b6625b937c668bb95 46aa99428a44ba489bb8 16aa86398745b969aa98 39ab5625b648c658bb97",
            "ddddd666666666666666 44ac8a25c84659b97aa6 37ab6628b9457b989b94 38ac5639c5466c779b95",
            "34ba466ba56bcb875885 44bb378aa46bbc773695 28d6579b769cba843974 ddccd665565666666666",
            "199867bb9a588ba55773 3ba948ba84496c656a94 36bb589b952778c848b4 3ba867c9873a5c846a82")),
        (15, 20, Bank(0,
            "89993a97b3897c369963 29ab44b5987b69857b93 78ab38b378ac58765a92 6b993a95c49a5c359a73",
            "6bc5478c5468c546bb85 87c7296b82a4a9379b96 48c8357ba375ba469ca6 8aa53a7c7398c638b954",
            "779c5834b6b6b9268b95 5aba3659b369b737ab94 38ab7436b667ca459ca6 97ab6a24b645b9289b96",
            "5aba365aa3679a47ab84 27bc6447d7768b658ba6 96ac6a27c5366a598ba5 76ac5726c5b68a468ba5",
            "56b9369a939bbb564883 47ba349aa37bcb565984 ddccd665566666666666 439c536bc68abb955686",
            "5bb837ba82898b368b73 29ca43bb94798b756a94 59b726ab828ab9478974 79ba48aa93886a764993",
            "5aa929b9a29a4b648a83 5ab827b9a37b6c578a83 6ab927b9938a6c547a83 28ba52ba967c68b35995",
            "89ab6958a4a7ca375952 6bc8389b837bb8379853 4abb6479b477cb466a53 8aca468b837bc7369843",
            "6aa936aaa27a9b359a73 28aa5299b6599b747ba4 67aa4878b4b98b446a92 99ab6878a42989667a93",
            "6a9a28a7c56a8c448a72 279962a7ab877ac45994 ddddd666666666666666 69a92799b4899b458a72"))
    ];

    // One-digit, tens, then ones. No high-confidence samples above 59 s.
    private static readonly Glyph[][] DeathDigits =
    [
        Bank(1,
            "4477bbaa669998aadd66766588dd55334488cc65336677cc55 335499aa776677bb99cc4466bb78bb3256bb89aa225588aa89 5599bbaa665488ccbb454455bbbb555555bbbb565555aaaa45 5577bbaa785566aadd66554499dd66545588dd66544488cc55",
            "4498bb9967336588bc77334499bb664498bbaa664499ccaa66 55aabb88554366aabc453355bb994455bbcc885555aabbaa45 4477aaaa888877badd77664488dd66335577cd66344577cc56 4388bb9945887777cc77656599cc443366cc99542299bbbb66",
            "3376aa9955886599cc66656599cc65439988cc772388bbbb33 55aaba88553377bbbb343366bbbb446799a9bc5555aabb7734 4487ba8967335599cc673344a9cc77449999bb774488ccaa55 3388bb9a55997767cc66555488cc333388bca9543399bbbb67",
            "3366aaab553388bbbb4555bbaabb6656bbbbbb883344779955 445588aa883365bbaa774488bbbb994499bbbbaa333356aa88 3376aa89675565aabb675444aacd7744aa88cc773388ccaa34 2244889a778876bbaa766588abbb993378aabbbb223355aa88",
            "4399bbab6643bbaa774433baaabb7733a988bb882277aa8844 336699bb993377bb99553388bbaa993367aaaaab224598aa77 3365aacc898888bc88445477aaaaaa22779999bb114499bb66 334499aa778876bbaa776577abba992266bbbbaa223476a988",
            "4366aaab7733aabb884422aabbaa883399aaaaaa2255aaaa66 445599aa994377bbaa553377bbaaaa3366bb99bb334499bb88 335599bb998877bb99555566bbaaaa2266ab88bb224488bb78 3355aa99668755cc88876554ccaaaa3344bbbbbb22558899aa",
            "66bbccbc675566aabb554466cc88554488cd66554488ba5545 6688bbcc99445588cc674454aabc665465cc99445466cd7744 445588aa996677bb99555566cc99aa2255ab98cc224388aa99 6677ccbb88998877cc7776669abb554355cc99333355cc7733",
            "4388aaaa5533ba99bb673299bbbb6644bb88bb772277aa9944 4355aabb773388bb99993277bbbbaa326699aaaa2255aaaa66 6688bbbb99777788cc785565aacc453355bb99443455bc7744 445599aa777777bb99995455bbbbaa226688aaaa0055aaaa66",
            "545599aa773366bb99ab3366abaabb334488aabb3355aaaa88 3377aaaa5533aa9aaa993388aabbaa224478bb992288aa9945 444499aa888888bc88bb5555aababb22557798bb2244a9aa76 337799aa4466bbaabb662299abbb7755aa88aa661166bb9934"),
        Bank(1,
            "77799aa8466aacc744488cc744488bb744477aa6 14499aa667799bb7b9987bb6a6566bb762255aa5 377bb887366cc989444bb988544bb999433aa875 9327799596477bb5a8666bb4b9855bb5b9954aa3",
            "687aa99734377bba33377aa7366abbb6366abbb9 044aaaa556565aa9a8865aa5966aaaa4545babb8 398aa89624477cc733399aa5477bb886499bbaa6 955aa996a5422aa9a7533ba497588aa3977abbb8",
            "055aa9a555488cc8a6566bc778766aba465aaaa3 687aa9a624498bb922288bb838888bb9277aa995 a659988495345dd795356cc766666bb877699aa3 398aa775255babb6333a9ab578877bd7488bb663",
            "9777699944499bbb344aabba37799bba34477888 23399894288aaaa36aa9aaa57aababb843366993 975989952669abb5299aabb7299aabb922255885 12266aa6565a9bb7788bbbb8788aabba53344887",
            "299aaaa63bb884524a9a9bb649877bb835599771 033999a8466bb995877bbaaa86699aab53377995 a9799bba455ba997333ba99b333aa87b33366aa9 987a99971889a995199aabb719998ab813377994"),
        Bank(0,
            "577aa7617bb78bb36ab55bb46aa78aa3366aa881 555998837aa77aa558899cc753387bb7388bb770 455999917aa99aa75aa66878599999a7633a9aa2 6aa99542a99aa882998998838aaaa7726aa99451",
            "97799aa5b6688cc4b5555bb4a5555bb4a5545aa3 899aa773a88cc883744cc774744cc774744bb773 655998827aa98aa56aa6699569988aa4266aa891 88899994a66bbaa3a3399aa4b4499aa393388993",
            "788aa99493377bb571188aa3699bb883988aa994 699aa77364499bb3433aa8827aabb7726aaaa992 7aaaa663566cb883266bb5647baaa5538aabb883 98799996a66aabb3b3387bb3b5588aa393377aa3",
            "587aa88464388bb462298ab399999aa4599bb993 6aa99662388cc773277bb884988aa8837bbaa562 666aa9a5a3288bb551177bb669977bb6977bb994 588aa773455bbbb3344a9bb479999bb4689aa771",
            "57799885554a9bc463389bb578888bb5588bb882 466aa883499ba8827aaaaaa48aababb433288882 444999a5666aaaa36aa99bb58aaaabb651166993 488aa6634aabb5528aaaa884aaabb9a335599662",
            "699aa7728bb773318aaaa993799a99a338899551 466aa9a47aaaa66049999ba568888bb643399881 55588895678aaaa26aaaaaa47aaaabc731166993 588aa9a36bb884515aa99aa459988bb436699771",
            "598aa7628bb883328bbaa8947aa999933999a561 455999956aabb6606a9aaaa588899bb733299882 477a99936bb994416bb99aa45aa88bb5266aa781 555889a5999aa660488aa996388aabb882299992",
            "565989957aaaa6606aaaa99569999bb743399992 8aaccaa585499ab4644bb884777cc554577bb343 899bbbb6a5566bb582299aa3755bb883966bb662 8bbbb884555bb774377cc5664aaaa4555ba88444",
            "599aa5518aa998825aabb9937889999339999551 899bbaa784488bb4733bb994866cc773766bb443 46699992699aaaa5377abbb639866aa5655aa881 377aa7725ba88aa3399aaba479977ab4277aa771",
            "465999936aa88ab6377aaaa459966bb7344bb881 488aa7727bb77ab3499aabb525588aa44a999771 599aa5529aa999927aabba93266aa8835aa99441 466aa9928aa9999756699cb842266aa7666bb882")
    ];

    // Whole amounts at 4 px tall. Unlabeled rows are negative examples.
    private static readonly string[] AmountLabels = ["11", "12", "13", "17", "21", "600", "1.1", "1.2"];
    private static readonly Glyph[] Amounts = Bank(0,
            "566ce7ad76665658f45c66665658e5a958765668c7c97666 668e89e66655666d86f67665665d86f77666666a86c77666 556cd8eb55555558d5bb88555556d5ab8a655557c59a8975", // 11
            "668e7ad56655657f89f67665656e88e67765656a88a77765 546bd8bd85555557c45d89655556c5bb6a955556b8cb9985", // 12
            "557f89ca5555555e94ab7655555d88c77765555a8cc97765", // 13
            "55bd5c875555558f6eb97655557f699c7765557b6a977665", // 17
            "556acaad65555554b96d78655559c65d7985556cca6c7875", // 21
            "18974aa76aa42c866a7897952b7c8a8987a617a95aa65aa4 686489a499838985c6d5b7a378a7b6d5c59357768994a973 687489b3aa839974b5c4b6b398a9b5c4c6c3577589849973", // 400
            "56ad85bd8555555c746c8865556c755e7995557b8b7c8985", // 1.1
            "56cc46bca554558c445aa875446c548c79a6547ba9bba986", // 1.2
            "448ba6bb9444444ba6c8a7654568d7c8b79545aba5bb9775",
            "38bb638aa54339ab93baa675348c9399c88736ba798ba776",
            "558f89aa6555556f96a77766565f97d78766555b88a67766",
            "559d9aab5555545b8aac665555aa468d776556ed98c95665",
            "997545998444aeb656bcb75589d8558ac865688677887665",
            "5ac8348bb54433b8338ab67549b544a9c8977cb9988aa787",
            "46da446ac74559aa4455b7656dcc5559a67657aa797ba876",
            "57d6468c755555e7589c976554d758cea87555b8978a8765",
            "56bc49d75555559e69c86655557d9cea7665557978a97655",
            "448bc69ca544443ac34ca7854588d68ab7a545ac86bb7676",
            "557bc7ea65555557d6db6655557b75bb7655669ca7a97665",
            "448d75cc5544445c88bc6864444b9cad8a854449879c8885",
            "49ba435ab94434ba336baa77469b346b9b795ab86a6ab977",
            "558bc8bd75555546d55c7865546b949a598555adb9ca7875",
            "4aa9335ba9434ba9335b99665b9c536b8b7848a96a6aa867",
            "56bd6b885555559e6ec87655558d8dbb8655557978887665",
            "6ac5547bb55458e5558ac66567f76698e776788787899766",
            "456ad9ad85555448c46c98655547c6bc89865556a9bb9975",
            "69cc7ba85554558d7979655457b96a8975545bba8cb86555",
            "58a846a9855456a646dca76558c657ccd875589787998765",
            "58bc5ae75555547c56d8665556c776ea765559ca99a87655",
            "449d88bc6544546c83ad7864544a868d7a9554499bbb7985",
            "7bb6459e755459b5557e86557b85566ea7659b9898998765",
            "57ba559e655556bb557e766566ae666e7765679a787a7765",
            "45ac85cb5544443a99ab6854448b6cad797446cca89b7874",
            "45bc448bc644448c448bc785446c44aac898446a989ab887",
            "4ab54579a54478c65589b765bbf85599c76567a787888665",
            "899545aa74449bc746ca865478d947cbb764699787998655",
            "48bc548bb644437b44abb78545b84499c99847b8898ba787",
            "45bba46bc75445cad546a675447bd648b597459b998a9686",
            "459ca559d65545baa545d68645bad654d687458aa6a6b787",
            "48bc6b775544547e7eb7665556c77aac76555bda89977655",
            "37aa79b96a9437ba628a499437aa95b6599536aa8ab96a95",
            "46bb45aba644447b35caa785446b45b8c898446aa89ba787",
            "4797985889534389c95bc94437c9babb9e83398588778764",
            "8986446bb5449cb65468d6659ac94598f776678787899766",
            "8995459ab5449cc645c7d66579e855c7c665699777898655",
            "448d8abb6544445b8bbb8864444a8a9d9984444988bb8875",
            "557e7abb5555555e7bab6655555e888d7765556b78aa7665",
            "56bd6bb8555545ae8bba7655559d7abb865555796aa87655",
            "49685ab59a834ba745d5a8a35a9c5a85b7a447678a969874",
            "4abb459bc54446ac4548977557ab555d67966ab97a8b7786",
            "36bb647ac84449cb7334b68649bca448b59846ab899a9687",
            "47bd747db544437d744ab775467d7439b7a648cb7999a886",
            "447ca6ac754445aaa35c786447ccd7aa78744569a9bb7765",
            "468b56ad95455588469bb76556d8559da87556a799bb8765",
            "559db7be7556555da45b56655559f4ab577556aba6b76765",
            "38ab7a978b9533696a978a95339769a988a735a559977a95",
            "55ae98ab5555555da5987655559b67d6776558dda9b77665",
            "559d88cb5555555b949b765555ab58c6785556ecacca7655",
            "58cd569c8655549c657b676556c7658e776559c9898b7765",
            "4aa94447d8445ca8335aa8665a8c547bca6848a96967a977",
            "59a846bb75446bbb56bca65457ab659bc755589887997655",
            "559da5db7555555ca5bb76655559e599a66556bc86bb7665",
            "5ae6679a665557f756a7776565f857d7876666b888977766",
            "46ac947ac854444b8445c786449b5559b6a846bb999ba887",
            "37aa9ab6aa9436bb65b48a73369b93b5a99436aa74a59984",
            "37aa68aa6aa428b9699a55a4269b989b67a32599679958a5",
            "47ab49d75555547c79a8665546c7acea77555adb76b86655",
            "6ad7459da55457d6555aa76568e7558d6775899888aa8765",
            "4ba9338ba5434bab439ab775489c5489c88748a8797aa676",
            "49bb436ac84444ab4435c87646ab4558b8895ab97a8bb988",
            "6bc446a9854447c557cb97556c8557abc7758c9787898765",
            "77946aa4996399b759c4b97369c767e5b9b5588577757875",
            "58e646b9855555e757dba76554d757a9c77555a887998766",
            "7a96448ba5449da75449a7557acb547c7765688889aa9765",
            "57a9556db54459bb755bc66559ac955ad675568987898665",
            "56bd5ad75555549e47d86665657d66da7666557a99a87665",
            "48b9337a95434ba933bb95755b9c53a9b98747aa6a7aa887",
            "5ba9446ac7445cb94444b8765b8d5449a68758b96a8ca876",
            "47ac6bb95544547c8baa665446c78bab66545adb6ab66655",
            "45ac99ba5444443a9b9a7754448b5b8c897446cb99ba7864",
            "58e74998555554e95cba766554d96cac9765559988987665",
            "556e96cb945555a996a8a45556ddd698b565555aa5bc7565",
            "59e656bd765555e6556d876555e7669b976655a888ba8766",
            "459c9aba6544433b8aab796444bc6a8c897446bba7ba5774",
            "46ac98bc5544443a939c6754448b668d798447bcbbba7874");
}
