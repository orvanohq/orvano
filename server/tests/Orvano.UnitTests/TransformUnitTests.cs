using Orvano.Modules.Storage;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Transforms;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The transform parameters, texts, geometry and settings of spec 0049 (AC-2, AC-3, AC-13, AC-15, AC-16).</summary>
public sealed class TransformUnitTests
{
    private static TransformParams? Parse(string query, out IReadOnlyList<Wire.Errors.FieldError> errors) =>
        TransformParams.Parse(QueryPairs.Parse(query), 4096, out errors);

    private static string Codes(string query)
    {
        Parse(query, out var errors);
        return string.Join(",", errors.Select(e => $"{e.Field}:{e.Code}"));
    }

    [Fact]
    public void No_key_is_no_transform()
    {
        Assert.Null(Parse("", out var errors));
        Assert.Empty(errors);
        Assert.Null(Parse("expires=1&signature=x&W=10", out errors));
        Assert.Empty(errors);
    }

    [Fact]
    public void Defaults_fill_in_and_the_present_keys_are_kept()
    {
        var parsed = Parse("w=300", out _)!;
        Assert.Equal(300, parsed.Width);
        Assert.Null(parsed.Height);
        Assert.Equal(TransformFit.Cover, parsed.Fit);
        Assert.Equal(TransformFormat.Origin, parsed.Format);
        Assert.Equal(80, parsed.Quality);
        Assert.Equal("w=300;h=0;fit=cover;format=origin;q=80", parsed.LinkText);
        Assert.Equal("w=300", parsed.QueryText);

        var full = Parse("q=50&format=webp&fit=contain&h=20&w=10", out _)!;
        Assert.Equal("w=10&h=20&fit=contain&format=webp&q=50", full.QueryText);
    }

    [Theory]
    [InlineData("w=", "w:invalid")]
    [InlineData("w=0", "w:invalid")]
    [InlineData("w=01", "w:invalid")]
    [InlineData("w=-1", "w:invalid")]
    [InlineData("w=+1", "w:invalid")]
    [InlineData("w=1.5", "w:invalid")]
    [InlineData("w=%EF%BC%91", "w:invalid")]
    [InlineData("w=123456", "w:invalid")]
    [InlineData("w=4097", "w:out_of_range")]
    [InlineData("h=99999", "h:out_of_range")]
    [InlineData("fit=Cover", "fit:invalid")]
    [InlineData("fit=", "fit:invalid")]
    [InlineData("format=jpg", "format:invalid")]
    [InlineData("format=avif", "format:invalid")]
    [InlineData("q=0", "q:invalid")]
    [InlineData("q=101", "q:out_of_range")]
    [InlineData("q=1000", "q:invalid")]
    [InlineData("w=1&w=1", "w:repeated")]
    [InlineData("w=x&q=0&fit=no", "w:invalid,fit:invalid,q:invalid")]
    public void Bad_values_are_field_errors(string query, string codes)
    {
        Assert.Null(Parse(query, out _));
        Assert.Equal(codes, Codes(query));
    }

    [Fact]
    public void Keys_are_case_sensitive_and_decoded()
    {
        Assert.Null(Parse("W=10&FORMAT=png", out var errors));
        Assert.Empty(errors);
        Assert.Equal(TransformFormat.Webp, Parse("form%61t=webp", out _)!.Format);
        Assert.True(TransformParams.AnyIn(QueryPairs.Parse("?q")));
        Assert.Equal("q:invalid", Codes("q"));
    }

    [Fact]
    public void Two_spellings_of_one_transform_share_the_link_text()
    {
        Assert.Equal(Parse("w=10", out _)!.LinkText, Parse("w=10&fit=cover&q=80&format=origin", out _)!.LinkText);
        Assert.NotEqual(Parse("w=10", out _)!.LinkText, Parse("w=10&q=81", out _)!.LinkText);
    }

    [Fact]
    public void A_plan_resolves_origin_one_side_and_png_quality()
    {
        var plan = TransformPlan.Resolve(Parse("w=10&fit=fill", out _)!, SourceFormat.Gif, 4096);
        Assert.Equal((10, 4096, TransformFit.Contain, OutputFormat.Png, 0), (plan.BoxWidth, plan.BoxHeight, plan.Fit, plan.Output, plan.Quality));
        Assert.Equal("t1;w=10;h=4096;fit=contain;format=png;q=0", plan.ResolvedText);
        Assert.Matches("^[0-9a-f]{64}$", plan.Key);
        Assert.Equal("image/png", plan.ContentType);

        var jpeg = TransformPlan.Resolve(Parse("w=10&h=10", out _)!, SourceFormat.Jpeg, 4096);
        Assert.Equal("t1;w=10;h=10;fit=cover;format=jpeg;q=80", jpeg.ResolvedText);
        Assert.Equal(OutputFormat.Webp, TransformPlan.Resolve(Parse("format=origin", out _)!, SourceFormat.Webp, 4096).Output);

        // The largest dimension setting is part of the key when a side is missing.
        Assert.NotEqual(plan.Key, TransformPlan.Resolve(Parse("w=10&fit=fill", out _)!, SourceFormat.Gif, 2048).Key);
    }

    [Theory]
    [InlineData("image/jpeg", "Jpeg")]
    [InlineData("image/png", "Png")]
    [InlineData("image/webp", "Webp")]
    [InlineData("image/gif", "Gif")]
    public void Four_types_are_sources(string type, string format) => Assert.Equal(format, TransformPlan.SourceOf(type)?.ToString());

    [Theory]
    [InlineData("image/svg+xml")]
    [InlineData("image/avif")]
    [InlineData("image/heic")]
    [InlineData("image/tiff")]
    [InlineData("image/bmp")]
    [InlineData("application/pdf")]
    [InlineData("IMAGE/PNG")]
    public void Other_types_are_not(string type) => Assert.Null(TransformPlan.SourceOf(type));

    [Theory]
    [InlineData("photo.jpeg", "photo.webp")]
    [InlineData("a.tar.gz", "a.tar.webp")]
    [InlineData(".jpg", ".jpg.webp")]
    [InlineData("noext", "noext.webp")]
    [InlineData("dir.v2/file", "dir.v2/file.webp")]
    [InlineData("trailing.", "trailing..webp")]
    public void The_download_name_takes_the_output_extension(string name, string expected) =>
        Assert.Equal(expected, TransformPlan.Resolve(Parse("format=webp", out _)!, SourceFormat.Png, 4096).NameFor(name));

    [Fact]
    public void The_etag_joins_the_source_hash_and_the_key()
    {
        var plan = TransformPlan.Resolve(Parse("w=1", out _)!, SourceFormat.Png, 4096);
        Assert.Equal($"\"abc-{plan.Key[..16]}\"", plan.ETagFor("abc"));
    }

    // AC-3: (source W, H, box w, h, fit) → crop and output.
    [Theory]
    [InlineData(1200, 800, 300, 4096, "Contain", 0, 0, 1200, 800, 300, 200)]
    [InlineData(1200, 800, 4096, 4096, "Contain", 0, 0, 1200, 800, 1200, 800)]
    [InlineData(1200, 800, 100, 100, "Contain", 0, 0, 1200, 800, 100, 67)]
    [InlineData(1200, 800, 100, 100, "Cover", 200, 0, 800, 800, 100, 100)]
    [InlineData(800, 1200, 100, 50, "Cover", 0, 400, 800, 400, 100, 50)]
    [InlineData(100, 100, 400, 200, "Cover", 0, 25, 100, 50, 100, 50)]
    [InlineData(1200, 800, 100, 100, "Fill", 0, 0, 1200, 800, 100, 100)]
    [InlineData(50, 40, 100, 100, "Fill", 0, 0, 50, 40, 50, 40)]
    [InlineData(10_000, 1, 10, 10, "Contain", 0, 0, 10_000, 1, 10, 1)]
    [InlineData(10_000, 1, 10, 10, "Cover", 4999, 0, 1, 1, 1, 1)]
    [InlineData(1, 1, 16384, 16384, "Cover", 0, 0, 1, 1, 1, 1)]
    public void The_size_rules_never_enlarge(long width, long height, long boxWidth, long boxHeight, string fit,
        long cropX, long cropY, long cropWidth, long cropHeight, long outWidth, long outHeight) =>
        Assert.Equal(new TransformLayout(cropX, cropY, cropWidth, cropHeight, outWidth, outHeight),
            TransformGeometry.Layout(width, height, boxWidth, boxHeight, Enum.Parse<TransformFit>(fit)));

    [Fact]
    public void Huge_sides_do_not_overflow()
    {
        var layout = TransformGeometry.Layout(int.MaxValue, int.MaxValue, 16384, 16384, TransformFit.Cover);
        Assert.Equal((16384L, 16384L), (layout.Width, layout.Height));
        Assert.True(layout.CropWidth <= int.MaxValue);
    }

    [Fact]
    public void Rounding_is_half_away_from_zero_and_at_least_one()
    {
        Assert.Equal(1, TransformGeometry.AtLeastOne(0.2));
        Assert.Equal(3, TransformGeometry.AtLeastOne(2.5));
        Assert.Equal(2, TransformGeometry.AtLeastOne(2.4999));
    }

    private static string? Failure(Action<TransformOptions> change, string root = "/var/lib/orvano/storage")
    {
        var options = new StorageOptions { RootPath = root };
        change(options.Transforms);
        var result = new StorageOptionsValidator().Validate(null, options);
        return result.Failed ? result.FailureMessage : null;
    }

    [Fact]
    public void The_default_settings_pass() => Assert.Null(Failure(_ => { }));

    [Theory]
    [InlineData("MaxInputBytes")]
    [InlineData("MaxInputPixels")]
    [InlineData("MaxOutputDimension")]
    [InlineData("MaxOutputPixels")]
    [InlineData("MaxConcurrent")]
    [InlineData("QueueTimeout")]
    [InlineData("CacheMaxBytes")]
    [InlineData("CacheMinFreeBytes")]
    public void Each_setting_has_a_range_named_in_its_error(string setting)
    {
        Action<TransformOptions> tooLow = setting switch
        {
            "MaxInputBytes" => t => t.MaxInputBytes = 1024,
            "MaxInputPixels" => t => t.MaxInputPixels = 999_999,
            "MaxOutputDimension" => t => t.MaxOutputDimension = 15,
            "MaxOutputPixels" => t => t.MaxOutputPixels = 65_535,
            "MaxConcurrent" => t => t.MaxConcurrent = 0,
            "QueueTimeout" => t => t.QueueTimeout = TimeSpan.FromMilliseconds(1500),
            "CacheMaxBytes" => t => t.CacheMaxBytes = 1024,
            _ => t => t.CacheMinFreeBytes = -1,
        };
        Action<TransformOptions> tooHigh = setting switch
        {
            "MaxInputBytes" => t => t.MaxInputBytes = StorageOptions.GiB + 1,
            "MaxInputPixels" => t => t.MaxInputPixels = 268_435_457,
            "MaxOutputDimension" => t => t.MaxOutputDimension = 16_385,
            "MaxOutputPixels" => t => t.MaxOutputPixels = 268_435_457,
            "MaxConcurrent" => t => t.MaxConcurrent = 65,
            "QueueTimeout" => t => t.QueueTimeout = TimeSpan.FromSeconds(61),
            "CacheMaxBytes" => t => t.CacheMaxBytes = 10L * 1024 * StorageOptions.GiB + 1,
            _ => t => t.CacheMinFreeBytes = 1024 * StorageOptions.GiB + 1,
        };
        Assert.Contains($"Storage:Transforms:{setting}", Failure(tooLow), StringComparison.Ordinal);
        Assert.Contains($"Storage:Transforms:{setting}", Failure(tooHigh), StringComparison.Ordinal);
    }

    [Fact]
    public void A_zero_cache_cap_turns_the_cache_off() => Assert.Null(Failure(t => t.CacheMaxBytes = 0));

    [Theory]
    [InlineData("relative/cache", true)]
    [InlineData("/var/lib/orvano/storage", true)]
    [InlineData("/var/lib/orvano/storage/", true)]
    [InlineData("/var/lib/orvano/storage/projects/cache", true)]
    [InlineData("/var/lib/orvano/storage/tmp", true)]
    [InlineData("/var/lib/orvano/storage/x/../projects", true)]
    [InlineData("/var/lib/orvano/storage/cache", false)]
    [InlineData("/var/lib/orvano/storage/projects-cache", false)]
    [InlineData("/var/cache/orvano", false)]
    public void The_cache_path_stays_out_of_the_blob_folders(string path, bool refused) =>
        Assert.Equal(refused, Failure(t => t.CachePath = path)?.Contains("Storage:Transforms:CachePath", StringComparison.Ordinal) ?? false);

    [Fact]
    public void Cache_paths_hold_only_ids_and_a_hash()
    {
        var root = Path.Combine(Path.GetTempPath(), "orvano-cache-unit");
        var cache = new TransformCache(Microsoft.Extensions.Options.Options.Create(new StorageOptions { RootPath = root }), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TransformCache>.Instance);
        var blob = new BlobKey(ProjectId.New(), BucketId.New(), Guid.NewGuid());
        var plan = TransformPlan.Resolve(Parse("w=10", out _)!, SourceFormat.Png, 4096);
        var path = cache.PathOf(blob, plan);
        Assert.Equal(Path.Combine(root, "cache", blob.Path.Replace('/', Path.DirectorySeparatorChar), plan.Key + ".png"), path);
    }

    /// <summary>A clock that moves on a millisecond at every read, so the cache's use order never ties or depends on timing.</summary>
    private sealed class StepClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (this)
            {
                _now = _now.AddMilliseconds(1);
                return _now;
            }
        }
    }

    private static (TransformCache Cache, string Root) NewCache(long maxBytes = 16 * StorageOptions.MiB, TimeProvider? time = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"orvano-cache-unit-{Guid.NewGuid():N}");
        var options = new StorageOptions { RootPath = root };
        options.Transforms.CacheMaxBytes = maxBytes;
        options.Transforms.CacheMinFreeBytes = 0;
        return (new TransformCache(Microsoft.Extensions.Options.Options.Create(options), time ?? TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TransformCache>.Instance), root);
    }

    private static string Put(TransformCache cache, BlobKey blob, string query, int size, bool admitted = true)
    {
        var plan = TransformPlan.Resolve(Parse(query, out _)!, SourceFormat.Png, 4096);
        var path = cache.PathOf(blob, plan);
        using (var temp = cache.CreateTemp(out var tempPath))
        {
            temp.Write(new byte[size]);
            temp.Flush();
            temp.Dispose();
            Assert.Equal(path, cache.Admit(tempPath, path, size, admitted));
        }

        return path;
    }

    [Fact]
    public async Task The_cache_trims_the_least_recently_used_to_90_percent_of_its_cap()
    {
        var (cache, root) = NewCache(time: new StepClock());
        try
        {
            cache.Start();
            var blob = new BlobKey(ProjectId.New(), BucketId.New(), Guid.NewGuid());
            const int Size = 1_900_000;
            var first = Put(cache, blob, "w=1", Size);
            for (var i = 2; i <= 8; i++)
            {
                Put(cache, blob, $"w={i}", Size);
            }

            // The first is used again, so it is no longer the least recent.
            cache.TryOpen(first)!.Dispose();

            // The trim runs in the background: wait for it before the next write, so the tenth is never counted in it.
            Put(cache, blob, "w=9", Size);
            await cache.TrimTask;
            Put(cache, blob, "w=10", Size);
            await cache.TrimTask;

            // The ninth took the total over the cap: the trim brought it to 90% or less (two went), and the tenth fit under the cap.
            Assert.True(cache.TotalBytes <= 16 * StorageOptions.MiB, $"total {cache.TotalBytes}");
            Assert.Equal(8L * Size, cache.TotalBytes);
            Assert.True(File.Exists(first));
            Assert.Equal(cache.TotalBytes, Directory.EnumerateFiles(Path.Combine(root, "cache", "projects"), "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length));

            // A result over an eighth of the cap is never kept.
            var plan = TransformPlan.Resolve(Parse("w=99", out _)!, SourceFormat.Png, 4096);
            using (var big = cache.CreateTemp(out var bigTemp))
            {
                big.Dispose();
                Assert.Null(cache.Admit(bigTemp, cache.PathOf(blob, plan), 3 * StorageOptions.MiB, admitted: true));
                File.Delete(bigTemp);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_restart_deletes_temporary_files_and_counts_what_is_there()
    {
        var (cache, root) = NewCache();
        try
        {
            cache.Start();
            var blob = new BlobKey(ProjectId.New(), BucketId.New(), Guid.NewGuid());
            Put(cache, blob, "w=1", 1000);
            Put(cache, blob, "w=2", 2000);
            using (cache.CreateTemp(out var leftover))
            {
                Assert.True(File.Exists(leftover));
            }

            File.WriteAllText(Path.Combine(root, "cache", "projects", "stray.txt"), "not a result");
            var (again, _) = (new TransformCache(Microsoft.Extensions.Options.Options.Create(new StorageOptions { RootPath = root }), TimeProvider.System,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<TransformCache>.Instance), root);
            again.Start();
            Assert.True(again.Ready);
            Assert.Equal(3000, again.TotalBytes);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "cache", "tmp")));

            again.DeleteBlob(blob);
            Assert.Equal(0, again.TotalBytes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_guest_key_is_admitted_on_its_second_ask()
    {
        var (cache, root) = NewCache();
        try
        {
            Assert.False(cache.ShouldAdmit("/a", credentialed: false));
            Assert.True(cache.ShouldAdmit("/a", credentialed: false));
            Assert.False(cache.ShouldAdmit("/b", credentialed: false));
            Assert.True(cache.ShouldAdmit("/c", credentialed: true));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
