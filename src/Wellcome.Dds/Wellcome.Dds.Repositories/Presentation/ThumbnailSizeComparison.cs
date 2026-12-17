using System;
using System.Collections.Generic;
using System.Linq;
using IIIF;
using Wellcome.Dds.IIIFBuilding;

namespace Wellcome.Dds.Repositories.Presentation;

/// <summary>
/// Turns comparisons of predicted and DLCS-made thumbnail sizes into a <see cref="ThumbnailSizeCheck"/>.
/// </summary>
public static class ThumbnailSizeComparison
{
    /// <summary>
    /// Sizes smallest first, as "w,h w,h ..."
    /// </summary>
    public static string Format(IEnumerable<Size>? sizes) =>
        sizes == null
            ? ""
            : string.Join(" ", sizes.OrderBy(s => s.Width).ThenBy(s => s.Height).Select(s => $"{s.Width},{s.Height}"));

    /// <summary>
    /// The record of a build-time check, from what <see cref="ThumbnailSizeDecorator"/> found.
    /// </summary>
    public static ThumbnailSizeCheck FromDecoratorResults(
        string manifestation, IReadOnlyCollection<ThumbnailSizeDecoratorResult> results, DateTime checkedAt)
    {
        var check = new ThumbnailSizeCheck
        {
            Manifestation = manifestation,
            Checked = checkedAt,
            Source = ThumbnailSizeCheck.SourceBuild,
            // A result with index -1 stands for the whole DLCS Manifest, not an image
            Images = results.Count(r => r.DdsIndex >= 0),
            SizesDiffer = results.Count(r => r.SizesDiffer),
            CountsDiffer = results.Count(r => r.CountsDiffer),
            Unmatched = results.Count(r => !r.Success),
            // the decorator changes the Manifest only when every image was matched
            Corrected = results.All(r => r.Success)
        };
        foreach (var result in results.Where(r => r.SizesDiffer || r.CountsDiffer).OrderBy(r => r.DdsIndex))
        {
            if (check.Differences.Count >= ThumbnailSizeCheck.MaxDifferences) break;
            check.Differences.Add(new ThumbnailSizeDifference
            {
                Index = result.DdsIndex,
                Asset = result.AssetIdPart,
                CountDiffers = result.CountsDiffer,
                Expected = Format(result.ComputedSizes),
                Actual = Format(result.GeneratedSizes)
            });
        }
        check.Problems = results.Where(r => !r.Success && r.Problem != null)
            .Select(r => r.Problem!)
            .Take(ThumbnailSizeCheck.MaxDifferences)
            .ToList();
        return check;
    }

    /// <summary>
    /// Compare predicted sizes with the sizes the DLCS made, matching images by asset id.
    /// </summary>
    /// <param name="predicted">Each image with a thumbnail, in Manifest order, with its predicted sizes</param>
    /// <param name="actual">The DLCS's thumbnail sizes, by asset id</param>
    public static ThumbnailSizeCheck Compare(
        string manifestation,
        IReadOnlyList<(string Asset, List<Size> Expected)> predicted,
        IReadOnlyDictionary<string, List<Size>> actual,
        DateTime checkedAt)
    {
        var check = new ThumbnailSizeCheck
        {
            Manifestation = manifestation,
            Checked = checkedAt,
            Source = ThumbnailSizeCheck.SourceLive,
            Images = predicted.Count
        };
        for (var i = 0; i < predicted.Count; i++)
        {
            var (asset, expected) = predicted[i];
            if (!actual.TryGetValue(asset, out var made))
            {
                check.Unmatched++;
                if (check.Problems.Count < ThumbnailSizeCheck.MaxDifferences)
                {
                    check.Problems.Add($"The DLCS has no thumbnail service for {asset} (image {i})");
                }
                continue;
            }

            var expectedText = Format(expected);
            var actualText = Format(made);
            if (expectedText == actualText) continue;

            var countDiffers = expected.Count != made.Count;
            if (countDiffers) check.CountsDiffer++;
            else check.SizesDiffer++;
            if (check.Differences.Count < ThumbnailSizeCheck.MaxDifferences)
            {
                check.Differences.Add(new ThumbnailSizeDifference
                {
                    Index = i,
                    Asset = asset,
                    CountDiffers = countDiffers,
                    Expected = expectedText,
                    Actual = actualText
                });
            }
        }
        return check;
    }
}
