using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Utils;
using Wellcome.Dds.Common;
using Wellcome.Dds.Dashboard.Models;
using Wellcome.Dds.Repositories.Presentation;

namespace Wellcome.Dds.Dashboard.Controllers;

/// <summary>
/// Thumbnail sizes the DDS predicts, compared with the sizes the DLCS (Appetiser) makes: the checks recorded
/// when Manifests are built (Dds:UseDlcsForThumbSizes), and a live check of one manifestation.
/// </summary>
public class ThumbSizesController : Controller
{
    private const int MaxListings = 20000;
    private const int MaxListed = 500;

    private readonly IThumbnailSizeCheckStore store;
    private readonly LiveThumbnailSizeChecker liveChecker;
    private readonly IIdentityService identityService;
    private readonly ILogger<ThumbSizesController> logger;

    public ThumbSizesController(
        IThumbnailSizeCheckStore store,
        LiveThumbnailSizeChecker liveChecker,
        IIdentityService identityService,
        ILogger<ThumbSizesController> logger)
    {
        this.store = store;
        this.liveChecker = liveChecker;
        this.identityService = identityService;
        this.logger = logger;
    }

    /// <summary>
    /// Checks recorded at build over the last few days, by day, and those that found differences.
    /// </summary>
    public async Task<ActionResult> Index(int days = 7)
    {
        days = Math.Clamp(days, 1, 90);
        var (listings, truncated) = await store.List(days, MaxListings);
        var model = ThumbSizesModel.From(days, listings, truncated, MaxListed);
        foreach (var listing in model.WithDifferences)
        {
            try
            {
                model.PathIds[listing.Manifestation] = identityService.GetIdentity(listing.Manifestation).PathElementSafe;
            }
            catch (FormatException)
            {
                // leave it as it is
            }
        }
        return View(model);
    }

    /// <summary>
    /// Compare one manifestation's predicted thumbnail sizes with the DLCS's now, beside its latest check at build.
    /// Reads only: nothing is built or stored.
    /// </summary>
    public async Task<ActionResult> Check(string id)
    {
        var ddsId = identityService.GetIdentity(id);
        var model = new ThumbSizesCheckModel
        {
            DdsIdentifier = ddsId,
            Recorded = await store.GetLatest(ddsId.Value)
        };
        try
        {
            model.Live = await liveChecker.Check(ddsId);
            if (model.Live == null)
            {
                model.LiveError = $"{ddsId.Value} is not a single manifestation, so it has no images of its own.";
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Live thumbnail size check failed for {Id}", ddsId.Value.LogSafe());
            model.LiveError = ex.Message;
        }
        return View(model);
    }
}
