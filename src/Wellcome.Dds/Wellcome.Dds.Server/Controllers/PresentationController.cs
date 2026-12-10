using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IIIF.Presentation;
using IIIF.Presentation.V2;
using IIIF.Presentation.V2.Strings;
using IIIF.Presentation.V3;
using IIIF.Presentation.V3.Strings;
using IIIF.Serialisation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.FeatureManagement.Mvc;
using Newtonsoft.Json.Linq;
using Utils;
using Utils.Web;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories;
using Wellcome.Dds.Repositories.Presentation;
using Wellcome.Dds.Repositories.Presentation.V2;
using Wellcome.Dds.Server.Conneg;
using Collection = IIIF.Presentation.V3.Collection;
using Manifest = IIIF.Presentation.V3.Manifest;
using Version = IIIF.Presentation.Version;

namespace Wellcome.Dds.Server.Controllers
{
    /// <summary>
    /// Mostly now just a Proxy to S3 resources made by WorkflowProcessor.
    /// </summary>
    [FeatureGate(FeatureFlags.PresentationServices)]
    [Route("[controller]")]
    [ApiController]
    public class PresentationController : ControllerBase
    {
        /// <summary>
        /// Canvases (and their annotation pages/annotations) and ranges are minted below a manifest's id but
        /// are never served on their own. Crawlers that blindly follow every JSON-LD id would otherwise send
        /// each one through identity resolution, storage and the database before getting a 404.
        /// The manifest part may contain slashes (born-digital ids do), and so may range ids (born-digital
        /// ranges are folder paths), but asset and annotation ids may not, and the canvas tail must match
        /// exactly what UriPatterns mints. Case and a trailing slash are ignored, as identity resolution
        /// ignores them too.
        /// </summary>
        private static readonly Regex NonDereferenceableResource = new(
            @"^.+/(canvases/[^/]+(/painting(/anno)?|/supplementing(/[^/]+)?|/classifying(/[^/]+)?)?|ranges/.+)/?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// A multi-copy work whose copies have more than one volume gets a Collection per copy, minted as
        /// "{work collection id}-copy-{n}" (MultiCopyState). Copy Collections are only stored embedded in the
        /// work's Collection, so they are served by extracting them from it. Multi-copy works are always
        /// b-numbers, which have no hyphens or slashes.
        /// </summary>
        private static readonly Regex CopyCollection = new(
            @"^(?<parent>[^/]+)-copy-(?<copy>\d+)/?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly DdsOptions ddsOptions;
        private readonly Helpers helpers;
        private readonly UriPatterns uriPatterns;
        private readonly DdsContext ddsContext;
        private readonly IIIIFBuilder iiifBuilder;
        private readonly ICatalogue catalogue;
        private readonly LinkRewriter linkRewriter;
        private readonly ILogger<PresentationController> logger;
        private readonly IIdentityService identityService;

        public PresentationController(
            ILogger<PresentationController> logger,
            IOptions<DdsOptions> options,
            Helpers helpers,
            UriPatterns uriPatterns,
            DdsContext ddsContext,
            IIIIFBuilder iiifBuilder,
            ICatalogue catalogue,
            LinkRewriter linkRewriter,
            IIdentityService identityService
            )
        {
            this.logger = logger;
            ddsOptions = options.Value;
            this.helpers = helpers;
            this.uriPatterns = uriPatterns;
            this.ddsContext = ddsContext;
            this.iiifBuilder = iiifBuilder;
            this.catalogue = catalogue;
            this.linkRewriter = linkRewriter;
            this.identityService = identityService;
        }

        /// <summary>
        /// The canonical route for IIIF resources.
        /// Supports content negotiation.
        ///
        /// This is simply a proxy to resources in S3.
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        [HttpGet("{*id}")] 
        public async Task<IActionResult> Index(string id)
        {
            logger.LogDebug("IIIF Resource request for {id}", id);
            if (id != null && NonDereferenceableResource.IsMatch(id))
            {
                // Let the CDN absorb repeat crawls; CDN-only, so a rebuild's invalidation clears it everywhere
                Response.CdnCacheForDays(30);
                return NotFound($"Not a dereferenceable resource: {id}");
            }
            if (id != null && CopyCollection.IsMatch(id))
            {
                var requestedVersion = Request.GetTypedHeaders().Accept.GetIIIFPresentationType(Version.V3);
                return await ServeCopyCollection(id, requestedVersion == Version.V2 ? Version.V2 : Version.V3);
            }
            DdsIdentity ddsId;
            try
            {
                ddsId = identityService.GetIdentity(id);
            }
            catch (FormatException)
            {
                return NotFound($"Not a valid identifier: {id}");
            }
            var redirect = RequiredRedirect(ddsId, id, ManifestTransformer);
            if (redirect != null)
            {
                logger.LogDebug("{id} required redirect to {redirect}", id, redirect);
                return Redirect(redirect);
            }
            // Return requested version if headers present, or fallback to known version
            var iiifVersion = Request.GetTypedHeaders().Accept.GetIIIFPresentationType(Version.V3);
            if (iiifVersion == Version.V3)
            {
                if (! await helpers.ExistsInStorage(ddsOptions.PresentationContainer, $"v3/{ddsId}"))
                {
                    logger.LogInformation("{ddsId} does not exist in storage on v3 path", ddsId.ToString());
                    return await HandleMissingPresentationResource(ddsId);
                }
            }
            return iiifVersion == Version.V2 ? await V2(ddsId.Value) : await V3(ddsId.Value);
        }

        /// <summary>
        /// The JSON is not in storage
        /// </summary>
        /// <param name="ddsId"></param>
        /// <returns></returns>
        private async Task<IActionResult> HandleMissingPresentationResource(DdsIdentity ddsId)
        {
            var id = ddsId.ToString();
            // The requested identifier does not exist in storage (e.g., in S3 bucket).
            // But we might have been asked for a different form of identifier, and we can redirect to the correct form.
            var alternative = ddsContext.GetManifestationByAnyIdentifier(id);
            if (alternative != null)
            {
                logger.LogInformation("Found alternative Manifestation for {id}: {altId}", id, alternative.ManifestationIdentifier);
                if (alternative.ManifestationIdentifier != id)
                {
                    // This was requested with an alternative identifier
                    logger.LogInformation("RedirectPermanent to {altId}", alternative.ManifestationIdentifier);
                    return RedirectPermanent(uriPatterns.Manifest(alternative.ManifestationIdentifier));
                }
                
                logger.LogInformation("Returning 404 as alternative has same id {id}", id);
                return NotFound();
            }
            
            // It's not a manifestation, but is it actually a collection?
            // There won't be JSON for that...
            return await ArchivesReference(id, true);
        }

        private string ManifestTransformer(string s)
        {
            var manifest = uriPatterns.Manifest(s);
            return linkRewriter.TransformIdentifier(manifest);
        }

        /// <summary>
        /// Non conneg explicit path for IIIF 2.1
        /// </summary>
        /// <param name="id">The resource identifier</param>
        /// <returns></returns>
        [HttpGet("v2/{*id}")]
        public Task<IActionResult> V2(string id) => id != null && CopyCollection.IsMatch(id)
            ? ServeCopyCollection(id, Version.V2)
            : GetIIIFResource($"v2/{id}", IIIFPresentation.ContentTypes.V2);

        /// <summary>
        /// Non conneg explicit path for IIIF 3.0
        /// </summary>
        /// <param name="id">The resource identifier</param>
        /// <returns></returns>
        [HttpGet("v3/{*id}")]
        public Task<IActionResult> V3(string id) => id != null && CopyCollection.IsMatch(id)
            ? ServeCopyCollection(id, Version.V3)
            : GetIIIFResource($"v3/{id}", IIIFPresentation.ContentTypes.V3);

        /// <summary>
        /// Serve a copy Collection (see <see cref="CopyCollection"/>) by extracting it from its work's stored
        /// Collection: from "items" in IIIF 3, where it gains a "partOf" pointing back to the work, or from
        /// "collections" in IIIF 2, where it already has "within". It takes the work's "@context".
        /// </summary>
        private async Task<IActionResult> ServeCopyCollection(string id, Version version)
        {
            var match = CopyCollection.Match(id);
            DdsIdentity parentId;
            try
            {
                parentId = identityService.GetIdentity(match.Groups["parent"].Value);
            }
            catch (FormatException)
            {
                return NotFound($"Not a valid identifier: {id}");
            }

            var isV2 = version == Version.V2;
            var parent = await helpers.LoadAsJson(ddsOptions.PresentationContainer, $"{(isV2 ? "v2" : "v3")}/{parentId}");
            if (parent == null)
            {
                return NotFound($"No IIIF resource found for {id}");
            }

            // Compare on the last path segment, so the stored domain doesn't matter
            var copySegment = $"/{parentId}-copy-{match.Groups["copy"].Value}";
            var idProperty = isV2 ? "@id" : "id";
            var copy = (parent[isV2 ? "collections" : "items"] as JArray)?
                .OfType<JObject>()
                .FirstOrDefault(item =>
                    item[idProperty]?.Value<string>()?.EndsWith(copySegment, StringComparison.OrdinalIgnoreCase) == true);
            if (copy == null)
            {
                return NotFound($"No IIIF resource found for {id}");
            }

            var result = new JObject { ["@context"] = parent["@context"]?.DeepClone() };
            foreach (var property in copy.Properties())
            {
                result[property.Name] = property.Value.DeepClone();
            }
            if (!isV2 && result["partOf"] == null)
            {
                result["partOf"] = new JArray(new JObject
                {
                    ["id"] = parent["id"]?.DeepClone(),
                    ["type"] = "Collection",
                    ["label"] = parent["label"]?.DeepClone()
                });
            }

            return CollectionContent(result.ToString(Newtonsoft.Json.Formatting.Indented),
                isV2 ? IIIFPresentation.ContentTypes.V2 : IIIFPresentation.ContentTypes.V3);
        }

        private async Task<IActionResult> GetIIIFResource(string path, string contentType)
        {
            logger.LogDebug("Serving IIIF Content for {path}", path.LogSafe());
            return await helpers.ServeIIIFContent(ddsOptions.PresentationContainer, path, contentType, this);
        }

        private IActionResult CollectionContent(IIIF.Presentation.V3.Collection coll)
        {
            logger.LogDebug("Returning V3 CollectionContent for {collectionId}", coll.Id);
            return CollectionContent(coll.AsJson(), IIIFPresentation.ContentTypes.V3);
        }
        
        private IActionResult CollectionContent(IIIF.Presentation.V2.Collection coll)
        {
            logger.LogDebug("Returning V2 CollectionContent for {collectionId}", coll.Id);
            return CollectionContent(coll.AsJson(), IIIFPresentation.ContentTypes.V2);
        }

        private IActionResult CollectionContent(string json, string contentType)
        {
            if (linkRewriter.RequiresRewriting())
            {
                return Content(linkRewriter.RewriteLinks(json), contentType);
            }
            return Content(json, contentType);
        }
        
        
        /// <summary>
        /// The root IIIF collection, IIIF 3.
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections")]
        [HttpGet("v3/collections")]
        public IActionResult TopLevelCollection()
        {
            logger.LogDebug("Request for V3 top level collection");
            var tlc = new Collection
            {
                Id = uriPatterns.CollectionForAggregation(),
                Label = new LanguageMap("en", "Wellcome Collection"),
                Items = new List<ICollectionItem>
                {
                    MakeAggregationCollection("subjects", "Works by subject"),
                    MakeAggregationCollection("genres", "Works by genre"),
                    MakeAggregationCollection("contributors", "Works by contributor"),
                    MakeAggregationCollection("digitalcollections", "Works by digital collection"),
                    MakeAggregationCollection("archives", "Archive collections")
                }
            };
            tlc.EnsurePresentation3Context();
            return CollectionContent(tlc);
        }
        
        /// <summary>
        /// The root IIIF collection, IIIF 2.
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections")]
        public IActionResult TopLevelCollectionV2()
        {
            logger.LogDebug("Request for V2 top level collection");
            var tlc = new IIIF.Presentation.V2.Collection
            {
                Id = uriPatterns.CollectionForAggregation().AsV2(),
                Label = new MetaDataValue("Wellcome Collection"),
                Collections = new List<IIIF.Presentation.V2.Collection>
                {
                    MakeAggregationCollectionV2("subjects", "Works by subject"),
                    MakeAggregationCollectionV2("genres", "Works by genre"),
                    MakeAggregationCollectionV2("contributors", "Works by contributor"),
                    MakeAggregationCollectionV2("digitalcollections", "Works by digital collection"),
                    MakeAggregationCollectionV2("archives", "Archive collections")
                }
            };
            tlc.EnsurePresentation2Context();
            return CollectionContent(tlc);
        }


        /// <summary>
        /// IIIF v3 top level collection for archives, replaces the "lightweight" v2 version
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/archives")]
        [HttpGet("v3/collections/archives")]
        public IActionResult ArchivesTopLevelCollection()
        {
            logger.LogDebug("Request for V3 top level ARCHIVES collection");
            var archiveRoot = CollectionForAggregationId("archives");
            var coll = new Collection
            {
                Id = archiveRoot,
                Label = new LanguageMap("en", "Archives at Wellcome Collection"),
                Items = new List<ICollectionItem>()
            };
            archiveRoot += "/";
            ArchiveCollectionTop noCollection = null;
            foreach (var topLevelArchiveCollection in ddsContext
                .GetTopLevelArchiveCollections()
                .OrderBy(tla => tla.Title))
            {
                if (topLevelArchiveCollection.ReferenceNumber == Manifestation.EmptyTopLevelArchiveReference)
                {
                    noCollection = topLevelArchiveCollection;
                }
                else
                {
                    coll.Items.Add(new Collection
                    {
                        Id = archiveRoot + topLevelArchiveCollection.ReferenceNumber,
                        Label = new LanguageMap("en", topLevelArchiveCollection.Title)
                    });
                }
            }

            if (noCollection != null)
            {
                coll.Items.Add(new Collection
                {
                    Id = archiveRoot + noCollection.ReferenceNumber,
                    Label = new LanguageMap("en", noCollection.Title)
                });
            }
            coll.EnsurePresentation3Context();
            return CollectionContent(coll);
        }

        /// <summary> 
        /// IIIF v2 top level collection for archives, replaces the "lightweight" v2 version
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections/archives")]
        public IActionResult ArchivesTopLevelCollectionV2()
        {
            logger.LogDebug("Request for V2 top level ARCHIVES collection");
            var archiveRoot = CollectionForAggregationId("archives").AsV2();
            var coll = new IIIF.Presentation.V2.Collection
            {
                Id = archiveRoot,
                Label = new MetaDataValue("Archives at Wellcome Collection"),
                Members = new List<IIIFPresentationBase>()
            };
            archiveRoot += "/";
            ArchiveCollectionTop noCollection = null;
            foreach (var topLevelArchiveCollection in ddsContext
                .GetTopLevelArchiveCollections()
                .OrderBy(tla => tla.Title))
            {
                if (topLevelArchiveCollection.ReferenceNumber == Manifestation.EmptyTopLevelArchiveReference)
                {
                    noCollection = topLevelArchiveCollection;
                }
                else
                {
                    coll.Members.Add(new IIIF.Presentation.V2.Collection
                    {
                        Id = archiveRoot + topLevelArchiveCollection.ReferenceNumber,
                        Label = new MetaDataValue(topLevelArchiveCollection.Title)
                    });
                }
            }

            if (noCollection != null)
            {
                coll.Members.Add(new IIIF.Presentation.V2.Collection
                {
                    Id = archiveRoot + noCollection.ReferenceNumber,
                    Label = new MetaDataValue(noCollection.Title)
                });
            }
            coll.EnsurePresentation2Context();
            return CollectionContent(coll);
        }
        
        /// <summary>
        /// IIIF 3 - Handles all archive CALM ref numbers.
        /// If this is actually a manifest it will redirect to the canonical DDS URL
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/archives/{*referenceNumber}")]
        [HttpGet("v3/collections/archives/{*referenceNumber}")]
        public async Task<IActionResult> ArchivesReference(string referenceNumber, bool fromPresentationPath = false)
        {
            logger.LogDebug("Handling potential V3 Archives reference {referenceNumber} on {requestPath}", 
                referenceNumber, Request.Path);
            Collection collection;
            if (referenceNumber == Manifestation.EmptyTopLevelArchiveReference)
            {
                logger.LogDebug("{referenceNumber} is top level collection", referenceNumber);
                collection = GetNoCollectionArchive();
            }
            else
            {
                var work = await catalogue.GetWorkByOtherIdentifier(referenceNumber);
                if (work == null)
                {
                    return NotFound();
                }
                var bornDigitalManifest = BornDigitalManifestFor(work);
                if (bornDigitalManifest != null)
                {
                    if (fromPresentationPath && bornDigitalManifest == referenceNumber)
                    {
                        // We are here because this very Manifest is not in storage: don't redirect to it again
                        logger.LogDebug("{referenceNumber} is a born digital item with nothing in storage, return 404", referenceNumber);
                        return NotFound();
                    }
                    logger.LogDebug("{referenceNumber} is born digital item {manifest}, redirecting", referenceNumber, bornDigitalManifest);
                    return Redirect(uriPatterns.Manifest(bornDigitalManifest));
                }
                if (work.HasIIIFDigitalLocation())
                {
                    logger.LogDebug("{referenceNumber} has digital location", referenceNumber);
                    var refAsDdsId = identityService.GetIdentity(referenceNumber);
                    // Should we instead get the work from the Manifestations table at this point?
                    var bNumber = ManifestBNumber(work);
                    if (bNumber.HasText())
                    {
                        logger.LogDebug("Found bNumber for {referenceNumber}: {bNumber}", referenceNumber, bNumber);
                        var bNumberAsDdsId = identityService.GetIdentity(bNumber);
                        // There's a slim chance of a circular redirect without checking this;
                        // don't redirect if it's already a b-number. It shouldn't be! 
                        if (refAsDdsId != bNumberAsDdsId)
                        {
                            logger.LogDebug("They are different, so redirecting to {bNumber}", bNumber);
                            return Redirect(uriPatterns.Manifest(bNumber));
                        }
                        logger.LogDebug("{refAsDdsId} and {bNumberAsDdsId} are the same so return 404", refAsDdsId, bNumberAsDdsId);
                        return NotFound();
                    }
                    
                    // TODO - need to decide whether to use the manifestations data or the digital location from the work
                    // we already have the digital location, what does it look like for born digital?
                    // or we can do this:
                    // ddsContext.GetManifestationByAnyIdentifier(referenceNumber);
                    // ... redirect... avoiding circular ref.
                    
                    logger.LogInformation("Has digital location but can't get bNumber for {referenceNumber}, return 404", referenceNumber);
                    // but for now:
                    return NotFound();
                }

                if (fromPresentationPath)
                {
                    var pattern = uriPatterns.CollectionForAggregation("archives", work.ReferenceNumber);
                    logger.LogDebug("The user has likely hacked back the URL path to get here, so redirect to {pattern}", pattern);
                    return Redirect(pattern);
                }
                logger.LogDebug("Build an archival node (hierarchical container) for {workId}", work.Id);
                collection = iiifBuilder.BuildArchiveNode(work);
                
            }

            if (collection == null)
            {
                logger.LogDebug("Could not build archival node so return 404");
                return NotFound();
            }
            
            collection.EnsurePresentation3Context();
            return CollectionContent(collection);
        }
        
        
        /// <summary>
        /// The b-number whose Manifest or Collection a work with a IIIF digital location points to. A work
        /// merged from a print and an e-record carries both b-numbers, and the catalogue may list the print
        /// one first, so prefer the b-number in the digital location itself; fall back to the first Sierra
        /// b-number for locations that don't name one.
        /// </summary>
        private static string ManifestBNumber(Work work) =>
            work.GetDigitisedBNumbers().FirstOrDefault() ?? work.GetSierraSystemBNumbers().FirstOrDefault();

        /// <summary>
        /// The identifier of the born digital Manifest the DDS has built for this work, if there is one.
        ///
        /// A born digital item has a Sierra record as well as its archive record, so its work carries a
        /// b-number, but there is no Manifest under that b-number: the Manifest is under the archive
        /// reference. The catalogue finds the work for a reference in any casing; the manifestations
        /// table has the reference as it is in storage.
        /// </summary>
        private string? BornDigitalManifestFor(Work work)
        {
            if (work.Id.IsNullOrWhiteSpace())
            {
                return null;
            }
            var manifestation = ddsContext.Manifestations.FirstOrDefault(mf => mf.WorkId == work.Id);
            if (manifestation?.ManifestationIdentifier == null || manifestation.PackageIdentifier.IsBNumber())
            {
                // Digitised: the b-number is taken from the work, which knows whether it is one Manifest or many
                return null;
            }
            return manifestation.ManifestationIdentifier;
        }

        /// <summary> 
        /// IIIF 2 - Handles all archive CALM ref numbers.
        /// If this is actually a manifest it will redirect to the canonical DDS URL
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections/archives/{*referenceNumber}")]
        public async Task<IActionResult> ArchivesReferenceV2(string referenceNumber)
        {
            logger.LogDebug("Handling potential V2 Archives reference {referenceNumber} on {requestPath}", 
                referenceNumber, Request.Path);
            IIIF.Presentation.V2.Collection collection;
            if (referenceNumber == Manifestation.EmptyTopLevelArchiveReference)
            {
                collection = GetNoCollectionArchiveV2();
            }
            else
            {
                var work = await catalogue.GetWorkByOtherIdentifier(referenceNumber);
                if (work == null)
                {
                    return NotFound();
                }
                var bornDigitalManifest = BornDigitalManifestFor(work);
                if (bornDigitalManifest != null)
                {
                    return Redirect(uriPatterns.Manifest(bornDigitalManifest).AsV2());
                }
                if (work.HasIIIFDigitalLocation())
                {
                    var bNumber = ManifestBNumber(work);
                    if (!bNumber.HasText())
                    {
                        return NotFound();
                    }
                    return Redirect(uriPatterns.Manifest(bNumber).AsV2());
                }

                var v3Coll = iiifBuilder.BuildArchiveNode(work);
                if (v3Coll == null)
                {
                    return NotFound();
                }
                collection = ConverterHelpers.GetIIIFPresentationBase<IIIF.Presentation.V2.Collection>(v3Coll);
                collection.Id = v3Coll.Id.AsV2();
                if (v3Coll.Items.HasItems())
                {
                    collection.Members = v3Coll.Items.Select(ConvertArchiveCollectionMemberToV2).ToList();
                }
            }
            collection.EnsurePresentation2Context();
            return CollectionContent(collection);
        }

        private IIIFPresentationBase ConvertArchiveCollectionMemberToV2(ICollectionItem item)
        {
            switch (item)
            {
                case Collection collection:
                    return new IIIF.Presentation.V2.Collection
                    {
                        Id = collection.Id.AsV2(),
                        Label = new MetaDataValue(collection.Label.ToString())
                    };
                case Manifest manifest:
                    return new IIIF.Presentation.V2.Manifest
                    {
                        Id = manifest.Id.AsV2(),
                        Label = new MetaDataValue(manifest.Label.ToString())
                    };
            }

            return null;
        }

        private Collection GetNoCollectionArchive()
        {
            logger.LogDebug("GetNoCollectionArchive V3");
            var collection = new Collection
            {
                Id = uriPatterns.CollectionForAggregation("archives", Manifestation.EmptyTopLevelArchiveReference),
                Label = new LanguageMap("en", Manifestation.EmptyTopLevelArchiveTitle),
                Items = new List<ICollectionItem>()
            };
            foreach (var manifestation in ddsContext.Manifestations.Where(m => m.CollectionTitle == "(no-title)"))
            {
                var labels = new[] {manifestation.PackageLabel, manifestation.ReferenceNumber};
                collection.Items.Add(new Manifest
                {
                    
                    Id = uriPatterns.Manifest(manifestation.PackageIdentifier),
                    Label = new LanguageMap("en", labels),
                    Thumbnail = manifestation.GetThumbnail()
                });
            }

            return collection;
        }
        
        
        private IIIF.Presentation.V2.Collection GetNoCollectionArchiveV2()
        {
            logger.LogDebug("GetNoCollectionArchive V2");
            var collection = new IIIF.Presentation.V2.Collection
            {
                Id = uriPatterns.CollectionForAggregation("archives", Manifestation.EmptyTopLevelArchiveReference).AsV2(),
                Label = new MetaDataValue(Manifestation.EmptyTopLevelArchiveTitle),
                Members = new List<IIIFPresentationBase>()
            };
            foreach (var manifestation in ddsContext.Manifestations.Where(m => m.CollectionTitle == "(no-title)"))
            {
                collection.Members.Add(new IIIF.Presentation.V2.Manifest
                {
                    Id = uriPatterns.Manifest(manifestation.PackageIdentifier).AsV2(),
                    Label = new MetaDataValue(manifestation.ReferenceNumber + " - " + manifestation.PackageLabel)
                });
            }

            return collection;
        }

        ObjectResult DynamicCollectionProblem()
        {
            return Problem("Dynamic collections are disabled because of too many requests", 
                null, 503, "Temporarily unavailable", null);
        }
        
        /// <summary>
        /// An aggregation - subjects, contributors etc
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/{aggregator}")]
        [HttpGet("v3/collections/{aggregator}")]
        public IActionResult Aggregation(string aggregator)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            logger.LogDebug("Building V3 aggregation for {aggregator}", aggregator);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            var coll = new Collection
            {
                Id = CollectionForAggregationId(aggregator),
                Label = new LanguageMap("en", $"Works by {apiType}, by initial"),
                Items = new List<ICollectionItem>()
            };
            var chunkInitials = ddsContext.GetChunkInitials(apiType);
            foreach (char initial in chunkInitials)
            {
                coll.Items.Add(new Collection
                {
                    Id = CollectionForAggregationId(aggregator, null, initial),
                    Label = new LanguageMap("en", $"{apiType}s starting with {initial}")
                });
            }
            coll.EnsurePresentation3Context();
            return CollectionContent(coll);
        }
        
        
        /// <summary>
        /// A partitioned aggregation - subjects, contributors etc
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/chunked/{aggregator}/{chunk}")]
        [HttpGet("v3/collections/chunked/{aggregator}/{chunk}")]        
        public IActionResult ChunkedAggregation(string aggregator, char chunk)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            logger.LogDebug("Building CHUNKED V3 aggregation for {aggregator}", aggregator);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            var coll = new Collection
            {
                Id = CollectionForAggregationId(aggregator),
                Label = new LanguageMap("en", "Works by " + apiType),
                Items = new List<ICollectionItem>()
            };
            var aggregation = ddsContext.GetChunkedAggregation(apiType, chunk);
            foreach (var aggregationMetadata in aggregation)
            {
                if (aggregationMetadata.Identifier != "Electronic_books.")
                {
                    coll.Items.Add(new Collection
                    {
                        Id = CollectionForAggregationId(aggregator, aggregationMetadata.Identifier),
                        Label = new LanguageMap("none", aggregationMetadata.Label)
                    });
                }
            }
            coll.EnsurePresentation3Context();
            return CollectionContent(coll);
        }
        
        
        
        
        /// <summary>
        /// An aggregation - subjects, contributors etc
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections/{aggregator}")]
        public IActionResult AggregationV2(string aggregator)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            logger.LogDebug("Building V2 aggregation for {aggregator}", aggregator);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            var coll = new IIIF.Presentation.V2.Collection
            {
                Id = CollectionForAggregationId(aggregator).AsV2(),
                Label = new MetaDataValue($"Works by {apiType}, by initial"),
                Members = new List<IIIFPresentationBase>()
            };
            
            var chunkInitials = ddsContext.GetChunkInitials(apiType);
            foreach (char initial in chunkInitials)
            {
                coll.Members.Add(new IIIF.Presentation.V2.Collection
                {
                    Id = CollectionForAggregationId(aggregator, null, initial).AsV2(),
                    Label = new MetaDataValue($"{apiType}s starting with {initial}")
                });
            }
            coll.EnsurePresentation2Context();
            return CollectionContent(coll);
        }
        
        /// <summary>
        /// A partitioned aggregation - subjects, contributors etc
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections/chunked/{aggregator}/{chunk}")]        
        public IActionResult ChunkedAggregationV2(string aggregator, char chunk)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            logger.LogDebug("Building CHUNKED V2 aggregation for {aggregator}", aggregator);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            var coll = new IIIF.Presentation.V2.Collection
            {
                Id = CollectionForAggregationId(aggregator).AsV2(),
                Label = new MetaDataValue("Works by " + apiType),
                Members = new List<IIIFPresentationBase>()
            };
            var aggregation = ddsContext.GetChunkedAggregation(apiType, chunk);
            foreach (var aggregationMetadata in aggregation)
            {
                if (aggregationMetadata.Identifier != "Electronic_books.")
                {
                    coll.Members.Add(new IIIF.Presentation.V2.Collection
                    {
                        Id = CollectionForAggregationId(aggregator, aggregationMetadata.Identifier).AsV2(),
                        Label = new MetaDataValue(aggregationMetadata.Label)
                    });
                }
            }
            coll.EnsurePresentation2Context();
            return CollectionContent(coll);
        }

        

        /// <summary>
        /// A Collection of Manifests with the given metadata
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/{aggregator}/{value}")]
        [HttpGet("v3/collections/{aggregator}/{value}")]
        public IActionResult ManifestsByAggregationValue(string aggregator, string value)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            logger.LogDebug("Building V3 ManifestsByAggregationValue for {aggregator}/{value}", aggregator, value);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            int total = ddsContext.GetAggregationCount(apiType, value);
            if (total > ddsOptions.IIIFCollectionAggregationMaxManifests)
            {
                return MakeManifestsByAggregationValueCollection(total, aggregator, value);
            }
            const int maxThumbnails = 50; // to avoid huge collections
            var coll = new Collection
            {
                Id = CollectionForAggregationId(aggregator, value),
                Items = new List<ICollectionItem>()
            };
            int thumbnailCount = 0;
            foreach (var result in ddsContext.GetAggregation(apiType, value))
            {
                var manifest = new Manifest
                {
                    Id = uriPatterns.Manifest(result.Manifestation.PackageIdentifier),
                    Label = new LanguageMap("none", result.Manifestation.PackageLabel)
                };
                coll.Items.Add(manifest);
                coll.Label ??= new LanguageMap("none", $"{result.CollectionLabel}: {result.CollectionStringValue}");
                if (thumbnailCount++ < maxThumbnails)
                {
                    manifest.Thumbnail = result.Manifestation.GetThumbnail();
                }
            }
            coll.EnsurePresentation3Context();
            Response.CacheForDays(30);
            return CollectionContent(coll);
        }

        private IActionResult MakeManifestsByAggregationValueCollection(int total, string aggregator, string value)
        {
            var coll = new Collection
            {
                Id = CollectionForAggregationId(aggregator, value),
                Items = new List<ICollectionItem>()
            };
            int pages = total / ddsOptions.IIIFCollectionAggregationMaxManifests;
            if (total % ddsOptions.IIIFCollectionAggregationMaxManifests > 0)
            {
                pages += 1;
            }
            int page = 1;
            while (page <= pages)
            {
                var start = (page - 1) * ddsOptions.IIIFCollectionAggregationMaxManifests + 1;
                var end = start + 99;  // Deliberately do not make this the exact number - this makes it more persistent
                var pageColl = new Collection
                {
                    Id = $"{coll.Id}/paged/{start}-{end}",
                    Label = new LanguageMap("en", $"Page {page} of {aggregator}/{value}")
                };
                coll.Items.Add(pageColl);
                page++;
            }
            
            coll.EnsurePresentation3Context();
            Response.CacheForDays(30);
            return CollectionContent(coll);
        }


        /// <summary>
        /// A Collection of Manifests with the given metadata
        /// </summary>
        /// <returns></returns>
        [HttpGet("collections/{aggregator}/{value}/paged/{range}")]
        [HttpGet("v3/collections/{aggregator}/{value}/paged/{range}")]
        public IActionResult ManifestsByAggregationValuePage(string aggregator, string value, string range)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            int skip = 0;
            int take = ddsOptions.IIIFCollectionAggregationMaxManifests;

            if (range.HasText() && range.IndexOf("-", StringComparison.Ordinal) != -1)
            {
                int rangeStart;
                if (int.TryParse(range.SplitByDelimiterIntoArray('-')[0], out rangeStart))
                {
                    skip = rangeStart - 1;
                }
            }
            
            var coll = new Collection
            {
                Id = $"{CollectionForAggregationId(aggregator, value)}/paged/{range}",
                Items = new List<ICollectionItem>()
            };
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            foreach (var result in ddsContext.GetAggregation(apiType, value, skip, take))
            {
                var manifest = new Manifest
                {
                    Id = uriPatterns.Manifest(result.Manifestation.PackageIdentifier),
                    Label = new LanguageMap("none", result.Manifestation.PackageLabel)
                };
                coll.Items.Add(manifest);
                coll.Label ??= new LanguageMap("none", $"{range} - {result.CollectionLabel}: {result.CollectionStringValue}");
            }
            coll.EnsurePresentation3Context();
            Response.CacheForDays(30);
            return CollectionContent(coll);
        }


        /// <summary>
        /// A Collection of Manifests with the given metadata
        /// </summary>
        /// <returns></returns>
        [HttpGet("v2/collections/{aggregator}/{value}")]
        public IActionResult ManifestsByAggregationValueV2(string aggregator, string value)
        {
            if (!ddsOptions.DynamicCollectionsEnabled)
            {
                return DynamicCollectionProblem();    
            }
            // NB - we haven't added the extra intermediate page for collections over 100 manifests to the V2
            // It's only in the V3. if we see people crawling the V2 and causing memory issues, that behaviour can
            // be reproduced here.
            logger.LogDebug("Building V2 ManifestsByAggregationValue for {aggregator}/{value}", aggregator, value);
            var apiType = Metadata.FromUrlFriendlyAggregator(aggregator);
            var coll = new IIIF.Presentation.V2.Collection
            {
                Id = CollectionForAggregationId(aggregator, value).AsV2(),
                Members = new List<IIIFPresentationBase>()
            };
            foreach (var result in ddsContext.GetAggregation(apiType, value))
            {
                var manifest = new IIIF.Presentation.V2.Manifest
                {
                    Id = uriPatterns.Manifest(result.Manifestation.PackageIdentifier).AsV2(),
                    Label = new MetaDataValue(result.Manifestation.PackageLabel)
                };
                coll.Members.Add(manifest);
                coll.Label ??= new MetaDataValue($"{result.CollectionLabel}: {result.CollectionStringValue}");
            }
            coll.EnsurePresentation2Context();
            Response.CacheForDays(30);
            return CollectionContent(coll);
        }
        
        
        private Collection MakeAggregationCollection(string aggregator, string label)
        {
            return new()
            {
                Id = CollectionForAggregationId(aggregator),
                Label = new LanguageMap("en", label)
            };
        }
        
        
        private IIIF.Presentation.V2.Collection MakeAggregationCollectionV2(string aggregator, string label)
        {
            return new()
            {
                Id = CollectionForAggregationId(aggregator).AsV2(),
                Label = new MetaDataValue(label)
            };
        }

        /// <summary>
        /// Allow ID domain to be rewritten for local dev convenience
        /// </summary>
        /// <param name="aggregator"></param>
        /// <param name="value"></param>
        /// <param name="chunk"></param>
        /// <returns></returns>
        private string CollectionForAggregationId(string aggregator, string value = null, char chunk = Char.MinValue)
        {
            string id;
            if (chunk != char.MinValue)
            {
                id = uriPatterns.CollectionForAggregation(aggregator, chunk);
            }
            else if (value != null)
            {
                id = uriPatterns.CollectionForAggregation(aggregator, value);
            }
            else
            {
                id = uriPatterns.CollectionForAggregation(aggregator);
            }

            if (string.IsNullOrWhiteSpace(ddsOptions.RewriteDomainLinksTo))
            {
                return id;
            }
            return id.Replace(ddsOptions.LinkedDataDomain!, ddsOptions.RewriteDomainLinksTo);

        }
        
        private string RequiredRedirect(DdsIdentity ddsId, string requestedForm, Func<string, string> transformer)
        {
            if (ddsId.PackageIdentifier.IsBNumber())
            {
                // Don't call NormaliseBNumber without some lightweight new-DDS-specific checks first
                if (requestedForm.Contains('_'))
                {
                    // Likely a manifestation identifier, proceed
                    return null;
                }
                if (requestedForm.StartsWith('b') && requestedForm.Length == 9)
                {
                    // looks like a normal b-number
                    char checkDigit = requestedForm[8];
                    if (Char.IsDigit(checkDigit) || 'x' == checkDigit)
                    {
                        // still looks like a normal b number. In the new DDS, where we don't expect 
                        // Sierra links directly, we WON'T normalise these. An incorrect check digit is a 404,
                        // rather than something we correct. However, if the check digit is `a` we will correct it.
                        return null;
                    }
                }
                var normalised = WellcomeLibraryIdentifiers.GetNormalisedBNumber(requestedForm, false);
                if (normalised != requestedForm)
                {
                    return transformer(normalised);
                }
            }

            if (ddsId.ToString() != requestedForm)
            {
                // We want the normalised form of the identifier
                return transformer(ddsId.ToString());
            }
            
            return null;
        }
    }
    
    

    static class PresentationControllerX
    {
        public static string AsV2(this string id)
        {
            return id.Replace("/presentation/", "/presentation/v2/");
        }
    }
}