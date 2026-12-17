using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DlcsWebClient.Config;
using IIIF;
using IIIF.ImageApi.V2;
using Microsoft.Extensions.Options;
using Wellcome.Dds.AssetDomain.Dlcs;
using Wellcome.Dds.AssetDomain.Mets;
using Wellcome.Dds.AssetDomainRepositories.DigitalObjects;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;

namespace Wellcome.Dds.Repositories.Presentation;

/// <summary>
/// Compares the thumbnail sizes the DDS predicts for a manifestation's images with the thumbnails the DLCS has
/// now, without building or storing anything. It does not depend on Dds:UseDlcsForThumbSizes, so it can stay
/// when that branch is removed, to spot-check that predictions still match what Appetiser makes.
/// </summary>
public class LiveThumbnailSizeChecker
{
    private readonly IMetsRepository metsRepository;
    private readonly ExternalIIIFReader externalIIIFReader;
    private readonly DlcsImageAccess imageAccess;

    public LiveThumbnailSizeChecker(
        IMetsRepository metsRepository,
        ExternalIIIFReader externalIIIFReader,
        IOptions<DlcsOptions> dlcsOptions)
    {
        this.metsRepository = metsRepository;
        this.externalIIIFReader = externalIIIFReader;
        var dlcs = dlcsOptions.Value;
        // as IIIFBuilder makes it, so the prediction is the builder's
        imageAccess = new DlcsImageAccess(dlcs.SizeModel, dlcs.RestrictedDownloadMaxWidth, dlcs.HoldAccessChanges);
    }

    /// <summary>
    /// Null if the identifier is not a single manifestation.
    /// </summary>
    public async Task<ThumbnailSizeCheck?> Check(DdsIdentity ddsId)
    {
        if (await metsRepository.GetAsync(ddsId) is not IManifestation manifestation)
        {
            return null;
        }
        var manifestationId = manifestation.Identifier;
        var predicted = Predict(manifestation);

        Dictionary<string, List<Size>> actual;
        try
        {
            actual = ActualSizes(await externalIIIFReader.LoadDlcsNamedQueryManifest(manifestationId));
        }
        catch (Exception e)
        {
            return new ThumbnailSizeCheck
            {
                Manifestation = manifestationId,
                Checked = DateTime.UtcNow,
                Source = ThumbnailSizeCheck.SourceLive,
                Images = predicted.Count,
                Unmatched = predicted.Count,
                Problems = { $"Unable to retrieve Manifest from DLCS: {e.Message}" }
            };
        }
        return ThumbnailSizeComparison.Compare(manifestationId, predicted, actual, DateTime.UtcNow);
    }

    /// <summary>
    /// The thumbnail sizes the builder gives each image (IIIFBuilderParts.GetCanvasImages): every available
    /// size but the first, which is the image's own size. An image with none gets no thumbnail service.
    /// </summary>
    public List<(string Asset, List<Size> Expected)> Predict(IManifestation manifestation)
    {
        var openImageMaxSize = imageAccess.OpenImageMaxSize(DlcsImageAccess.PermitsHighRes(manifestation));
        var predicted = new List<(string Asset, List<Size> Expected)>();
        foreach (var physicalFile in manifestation.Sequence ?? [])
        {
            if (physicalFile.Family != AssetFamily.Image || physicalFile.StorageIdentifier == null) continue;
            var thumbSizes = physicalFile.GetAvailableSizes(openImageMaxSize).Skip(1).ToList();
            if (thumbSizes.Count > 0)
            {
                predicted.Add((physicalFile.StorageIdentifier, thumbSizes));
            }
        }
        return predicted;
    }

    /// <summary>
    /// The DLCS's thumbnail sizes by asset id: the last path segment of each canvas's thumbnail service,
    /// as ThumbnailSizeDecorator reads it.
    /// </summary>
    public static Dictionary<string, List<Size>> ActualSizes(IIIF.Presentation.V3.Manifest dlcsManifest)
    {
        var actual = new Dictionary<string, List<Size>>();
        foreach (var canvas in dlcsManifest.Items ?? [])
        {
            if (canvas.Thumbnail?.FirstOrDefault()?.Service?.OfType<ImageService2>().FirstOrDefault() is
                { Id: not null } thumbService)
            {
                actual[thumbService.Id.Split('/')[^1]] = thumbService.Sizes ?? [];
            }
        }
        return actual;
    }
}
