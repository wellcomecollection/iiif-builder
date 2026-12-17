using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Utils;
using Utils.Aws.S3;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;

namespace Wellcome.Dds.Repositories.Presentation;

/// <summary>
/// One line of the dashboard's list of checks, read from an S3 key alone.
/// </summary>
public record ThumbnailSizeCheckListing(
    DateTime Checked, string Manifestation, int Images, int SizesDiffer, int CountsDiffer, int Unmatched)
{
    public bool HasDifferences => SizesDiffer > 0 || CountsDiffer > 0 || Unmatched > 0;
}

public interface IThumbnailSizeCheckStore
{
    Task Save(ThumbnailSizeCheck check, CancellationToken cancellationToken = default);
    Task<ThumbnailSizeCheck?> GetLatest(string manifestation);
    Task<(List<ThumbnailSizeCheckListing> Listings, bool Truncated)> List(int days, int max);
}

/// <summary>
/// Keeps build-time thumbnail size checks in the presentation bucket, under a prefix the server never serves:
/// the latest check for each manifestation, and an index by day whose keys carry the counts, so that the
/// dashboard can summarise many checks from a listing without reading each one.
/// No schema change: this is how the checks stay out of the instrumentation database.
/// </summary>
public class ThumbnailSizeCheckStore : IThumbnailSizeCheckStore
{
    public const string Prefix = "_thumb-size-checks/";
    private const string LatestPrefix = Prefix + "latest/";
    private const string DaysPrefix = Prefix + "days/";
    private const string DayFormat = "yyyy-MM-dd";
    private const string TimeFormat = "HHmmssfff";

    private readonly IAmazonS3 s3;
    private readonly DdsOptions ddsOptions;
    private readonly ILogger<ThumbnailSizeCheckStore> logger;

    public ThumbnailSizeCheckStore(
        INamedAmazonS3ClientFactory s3ClientFactory,
        IOptions<DdsOptions> ddsOptions,
        ILogger<ThumbnailSizeCheckStore> logger)
    {
        s3 = s3ClientFactory.Get(NamedClient.Dds);
        this.ddsOptions = ddsOptions.Value;
        this.logger = logger;
    }

    public static string LatestKey(string manifestation) => $"{LatestPrefix}{manifestation}.json";

    /// <summary>
    /// days/{day}/{time}_{images}_{sizesDiffer}_{countsDiffer}_{unmatched}_{escaped manifestation}.json
    /// The manifestation goes last, escaped, because it may contain '_' or '/'.
    /// </summary>
    public static string DayKey(ThumbnailSizeCheck check)
    {
        var at = check.Checked.ToUniversalTime();
        return $"{DaysPrefix}{at.ToString(DayFormat, CultureInfo.InvariantCulture)}/" +
               $"{at.ToString(TimeFormat, CultureInfo.InvariantCulture)}_{check.Images}_{check.SizesDiffer}_" +
               $"{check.CountsDiffer}_{check.Unmatched}_{Uri.EscapeDataString(check.Manifestation)}.json";
    }

    public static ThumbnailSizeCheckListing? ParseDayKey(string key)
    {
        if (!key.StartsWith(DaysPrefix) || !key.EndsWith(".json")) return null;
        var path = key[DaysPrefix.Length..^".json".Length];
        var slash = path.IndexOf('/');
        if (slash < 0) return null;
        var parts = path[(slash + 1)..].Split('_', 6);
        if (parts.Length != 6) return null;
        if (!DateTime.TryParseExact(path[..slash] + parts[0], DayFormat + TimeFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)) return null;
        if (!int.TryParse(parts[1], out var images) || !int.TryParse(parts[2], out var sizes) ||
            !int.TryParse(parts[3], out var counts) || !int.TryParse(parts[4], out var unmatched)) return null;
        return new ThumbnailSizeCheckListing(at, Uri.UnescapeDataString(parts[5]), images, sizes, counts, unmatched);
    }

    /// <summary>
    /// Store a check as the manifestation's latest and in the day index. Never throws: a failure is logged,
    /// because the record must not fail a workflow job.
    /// </summary>
    public async Task Save(ThumbnailSizeCheck check, CancellationToken cancellationToken = default)
    {
        try
        {
            var json = JsonConvert.SerializeObject(check, Formatting.Indented);
            foreach (var key in new[] { LatestKey(check.Manifestation), DayKey(check) })
            {
                await s3.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = ddsOptions.PresentationContainer,
                    Key = key,
                    ContentType = "application/json",
                    ContentBody = json
                }, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not store the thumbnail size check for {Manifestation}",
                check.Manifestation.LogSafe());
        }
    }

    /// <summary>
    /// The latest build-time check for a manifestation, or null if there is none (or it can't be read).
    /// </summary>
    public async Task<ThumbnailSizeCheck?> GetLatest(string manifestation)
    {
        var key = LatestKey(manifestation);
        try
        {
            using var response = await s3.GetObjectAsync(ddsOptions.PresentationContainer, key);
            using var reader = new StreamReader(response.ResponseStream, Encoding.UTF8);
            return JsonConvert.DeserializeObject<ThumbnailSizeCheck>(await reader.ReadToEndAsync());
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            // S3 answers 403 for a missing key to a caller that may not list the bucket
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the thumbnail size check {Key}", key.LogSafe());
            return null;
        }
    }

    /// <summary>
    /// Checks recorded on the last <paramref name="days"/> days (UTC), newest day first, at most
    /// <paramref name="max"/>; Truncated says whether there were more.
    /// </summary>
    public async Task<(List<ThumbnailSizeCheckListing> Listings, bool Truncated)> List(int days, int max)
    {
        var listings = new List<ThumbnailSizeCheckListing>();
        var today = DateTime.UtcNow.Date;
        for (var d = 0; d < days; d++)
        {
            var request = new ListObjectsV2Request
            {
                BucketName = ddsOptions.PresentationContainer,
                Prefix = $"{DaysPrefix}{today.AddDays(-d).ToString(DayFormat, CultureInfo.InvariantCulture)}/"
            };
            ListObjectsV2Response response;
            var dayListings = new List<ThumbnailSizeCheckListing>();
            do
            {
                response = await s3.ListObjectsV2Async(request);
                dayListings.AddRange((response.S3Objects ?? []).Select(o => ParseDayKey(o.Key))
                    .OfType<ThumbnailSizeCheckListing>());
                request.ContinuationToken = response.NextContinuationToken;
            } while (response.IsTruncated == true && listings.Count + dayListings.Count < max);

            listings.AddRange(dayListings.OrderByDescending(l => l.Checked));
            if (listings.Count >= max || response.IsTruncated == true)
            {
                return (listings.Take(max).ToList(), true);
            }
        }
        return (listings, false);
    }
}
