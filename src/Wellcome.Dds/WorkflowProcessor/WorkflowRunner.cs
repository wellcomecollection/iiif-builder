using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CsvHelper;
using IIIF.Presentation;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Utils;
using Wellcome.Dds;
using Wellcome.Dds.AssetDomain;
using Wellcome.Dds.AssetDomain.Dlcs.Ingest;
using Wellcome.Dds.AssetDomain.Mets;
using Wellcome.Dds.AssetDomain.Workflow;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.Identifiers;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories.Presentation.SpecialState;
using Wellcome.Dds.Repositories.Pdf;
using AccessCondition = Wellcome.Dds.Common.AccessCondition;
using Version = IIIF.Presentation.Version;

namespace WorkflowProcessor
{
    /// <summary>
    /// Main task runner for WorkflowProcessor
    /// </summary>
    public class WorkflowRunner
    {
        private readonly IIngestJobRegistry ingestJobRegistry;
        private readonly ILogger<WorkflowRunner> logger;
        private readonly RunnerOptions runnerOptions;
        private readonly IDds dds;
        private readonly IIIIFBuilder iiifBuilder;
        private readonly IMetsRepository metsRepository;
        private readonly DdsOptions ddsOptions;
        private readonly ICatalogue catalogue;
        private readonly BucketWriter bucketWriter;
        private readonly AltoDerivedAssetBuilder altoBuilder;
        private readonly ICacheInvalidationPathPublisher cacheInvalidationPathPublisher;
        private readonly IMemoryCache memoryCache;
        private readonly IIdentityService identityService;
        private readonly IPdfThumbnailService pdfThumbnailService;
        private readonly IIdentityCrossCheck identityCrossCheck;

        public WorkflowRunner(
            IIngestJobRegistry ingestJobRegistry, 
            IOptions<RunnerOptions> runnerOptions,
            ILogger<WorkflowRunner> logger,
            IDds dds,
            IIIIFBuilder iiifBuilder,
            IMetsRepository metsRepository,
            IOptions<DdsOptions> ddsOptions,
            ICatalogue catalogue,
            BucketWriter bucketWriter,
            AltoDerivedAssetBuilder altoBuilder,
            ICacheInvalidationPathPublisher cacheInvalidationPathPublisher,
            IMemoryCache memoryCache,
            IIdentityService identityService,
            IPdfThumbnailService pdfThumbnailService,
            IIdentityCrossCheck identityCrossCheck)
        {
            this.ingestJobRegistry = ingestJobRegistry;
            this.logger = logger;
            this.runnerOptions = runnerOptions.Value;
            this.dds = dds;
            this.iiifBuilder = iiifBuilder;
            this.metsRepository = metsRepository;
            this.ddsOptions = ddsOptions.Value;
            this.catalogue = catalogue;
            this.bucketWriter = bucketWriter;
            this.altoBuilder = altoBuilder;
            this.cacheInvalidationPathPublisher = cacheInvalidationPathPublisher;
            this.memoryCache = memoryCache;
            this.identityService = identityService;
            this.pdfThumbnailService = pdfThumbnailService;
            this.identityCrossCheck = identityCrossCheck;
        }

        public async Task ProcessJob(WorkflowJob job, CancellationToken cancellationToken = default)
        {
            logger.LogInformation("JQ {ddsId} - ProcessJob. Job is {fullState}", job.Identifier, job.PrintState());
            var ddsIdentifier = identityService.GetIdentity(job.Identifier);
            job.Taken = DateTime.UtcNow;
            var jobOptions = runnerOptions;
            if (job.WorkflowOptions != null)
            {
                // Allow an individual job to override the processor options
                jobOptions = RunnerOptions.FromInt32(job.WorkflowOptions.Value);
            }

            if (!jobOptions.HasWorkToDo())
            {
                job.Error = $"No work specified in jobOptions ({job.WorkflowOptions})";
            }
            
            Work work = null;
            bool logMissingWork = false;
            bool askedCatalogueForWork = false;
            IdentityCrossCheckResult crossCheckResult = null;
            try
            {
                if (jobOptions.RegisterImages)
                {
                    logger.LogInformation("JQ {ddsId} ProcessJob: need to register images", job.Identifier);
                    var batchResponse = await ingestJobRegistry.RegisterImages(ddsIdentifier);
                    logger.LogInformation("JQ {ddsId} - Created {jobLength} ingest jobs", job.Identifier, batchResponse.Length);
                    if (batchResponse.Length > 0)
                    {
                        job.FirstDlcsJobId = batchResponse[0].Id;
                        job.DlcsJobCount = batchResponse.Length;
                        
                        if (ddsOptions.UseDlcsForThumbSizes)
                        {
                            // The DLCS Ingest Job has been registered, but not picked up yet
                            job.IngestJobStarted = DateTime.UtcNow;
                            
                            if (jobOptions.HasWorkDependentOnDlcs())
                            {
                                // Should we do this:
                                // make eligible for taking again...
                                job.Waiting = true; 
                                // ...but without the register images option
                                job.WorkflowOptions = jobOptions.WithoutRegisterImages().ToInt32();
                                logger.LogInformation("JQ {identifier} Keeping job open for dependent options", ddsIdentifier);
                            
                                // ...or should we create a new job here and finish the old one?
                                // Maybe we add an OriginalJobOptions field for reporting/visibility
                            }
                            else
                            {
                                job.TotalTime = (long) (DateTime.UtcNow - job.Taken.Value).TotalMilliseconds;
                                logger.LogInformation("JQ {identifier} - Processed in {TotalTime} ms", ddsIdentifier, job.TotalTime);
                                job.Finished = true;
                            }
                            // We can't do any other options if we've just kicked off some ingests
                            return;
                        }
                    }
                }

                if (jobOptions.RefreshFlatManifestations)
                {
                    // The catalogue knows the work by its package identifier, not by volume/issue ids
                    work = await catalogue.GetWorkByOtherIdentifier(ddsIdentifier.PackageIdentifier);
                    askedCatalogueForWork = true;
                    crossCheckResult = CrossCheckWithRegistry(ddsIdentifier, work);
                    if (work != null)
                    {
                        logger.LogInformation("JQ {identifier} RefreshFlatManifestations", ddsIdentifier);
                        await dds.RefreshManifestations(ddsIdentifier, work);
                    }
                    else
                    {
                        logMissingWork = true;
                    }
                }

                if (jobOptions.RebuildIIIF)
                {
                    if (!askedCatalogueForWork)
                    {
                        work = await catalogue.GetWorkByOtherIdentifier(ddsIdentifier.PackageIdentifier);
                        crossCheckResult = CrossCheckWithRegistry(ddsIdentifier, work);
                    }
                    else
                    {
                        // as before: ask again if the first answer was no work
                        work ??= await catalogue.GetWorkByOtherIdentifier(ddsIdentifier.PackageIdentifier);
                    }
                    if (work != null)
                    {
                        logger.LogInformation("JQ {identifier} RebuildIIIF", ddsIdentifier);
                        await RebuildIIIF(job, work);
                    }
                    else
                    {
                        logMissingWork = true;
                    }
                }

                if (jobOptions.RebuildIIIF && ddsIdentifier.Generator == Generator.Archivematica)
                {
                    // Born-digital packages may contain PDFs; store the thumbnail /thumb serves before
                    // anyone asks for it. Never fails the job: /thumb and the dashboard can generate later.
                    await EnsurePdfThumbnails(ddsIdentifier, cancellationToken);
                }

                if (jobOptions.RebuildTextCaches || jobOptions.RebuildAllAnnoPageCaches)
                {
                    // This criterion could change, but for now it's the simplest test; we only have ALTO for Goobi-processed things.
                    if (ddsIdentifier.Generator == Generator.Goobi)
                    {
                        logger.LogInformation("JQ {identifier} RebuildAltoDerivedAssets", ddsIdentifier);
                        await altoBuilder.RebuildAltoDerivedAssets(job, jobOptions, cancellationToken);
                    }
                }

                if (logMissingWork)
                {
                    await SetJobErrorMessage(job);
                }

                if (job.FlushCache)
                {
                    var errors = await cacheInvalidationPathPublisher.PublishInvalidation(job.Identifier, jobOptions.RebuildTextCaches);
                    if (errors.Length > 0)
                    {
                        logger.LogWarning("Error flushing caches:");
                        foreach (var error in errors)
                        {
                            logger.LogWarning(error);
                        }
                    }
                }
                job.TotalTime = (long) (DateTime.UtcNow - job.Taken.Value).TotalMilliseconds;
                job.Finished = true;
                logger.LogInformation("JQ {JobId} Processed in {TotalTime} ms", ddsIdentifier, job.TotalTime);
            }
            catch (Exception ex) when (DeletedInStorageException.Find(ex) is { } deleted)
            {
                // Not a failure: there is nothing to build. The job finishes and says why.
                job.Error = ("Deleted in storage: " + deleted.Message).SummariseWithEllipsis(240);
                job.TotalTime = (long) (DateTime.UtcNow - job.Taken!.Value).TotalMilliseconds;
                job.Finished = true;
                logger.LogWarning("JQ {identifier} - {message}", ddsIdentifier, deleted.Message);
            }
            catch (Exception ex)
            {
                job.Error = ex.Message.SummariseWithEllipsis(240);
                logger.LogError(ex, "Error in workflow runner");
            }
            finally
            {
                // After everything else that can set the job's error, so that a real error is never lost.
                RecordCrossCheck(job, crossCheckResult);
                if (memoryCache is MemoryCache {Count: > 0} cache)
                {
                    logger.LogInformation("Compacting memory cache with {MemoryCount} items after processing {JobId}",
                        cache.Count,
                        ddsIdentifier);
                    cache.Compact(100);
                }
            }
        }

        /// <summary>
        /// Dds:IdentifiersApiMode = Shadow. Ask the catalogue's identifier registry which work the
        /// package belongs to and compare with the work the catalogue search has just given.
        /// The check logs its result and never throws; nothing that is built depends on it.
        /// </summary>
        private IdentityCrossCheckResult CrossCheckWithRegistry(DdsIdentity ddsIdentifier, Work searchWork)
        {
            if (ddsOptions.IdentifiersApiMode != IdentifiersApiMode.Shadow)
            {
                return null;
            }
            return identityCrossCheck.Check(ddsIdentifier, searchWork?.Id);
        }

        /// <summary>
        /// Anything other than agreement is put on the job, where it can be seen and counted in the
        /// dashboard and outlives the logs. The message is the same for every job with that outcome,
        /// so the dashboard's matching-errors count groups them; the ids are in the log line and on
        /// the dashboard's identifier resolve page. A job that already has an error keeps it, with
        /// this added.
        /// </summary>
        private static void RecordCrossCheck(WorkflowJob job, IdentityCrossCheckResult result)
        {
            var message = result?.GetJobMessage();
            if (message == null)
            {
                return;
            }
            job.Error = job.Error.HasText() ? $"{job.Error} | {message}" : message;
        }

        private async Task EnsurePdfThumbnails(DdsIdentity ddsIdentifier, CancellationToken cancellationToken)
        {
            try
            {
                var results = await pdfThumbnailService.EnsureThumbnailsForPackage(ddsIdentifier, cancellationToken: cancellationToken);
                foreach (var result in results)
                {
                    logger.LogInformation("JQ {identifier} PDF thumbnail: {result}", ddsIdentifier, result);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "JQ {identifier} PDF thumbnail generation failed", ddsIdentifier);
            }
        }

        private async Task SetJobErrorMessage(WorkflowJob job)
        {
            IManifestation manifestation = null;
            // Just look at the first one for now
            logger.LogInformation("JQ {identifier} - Setting job error message", job.Identifier);
            var ddsId = identityService.GetIdentity(job.Identifier);
            await foreach (var manifestationInContext in metsRepository.GetAllManifestationsInContext(ddsId))
            {
                if (manifestationInContext.Manifestation.Partial)
                {
                    var manifestationDdsId = identityService.GetIdentity(manifestationInContext.Manifestation.Identifier);
                    logger.LogInformation("JQ {identifier} - Error manifestation is partial, getting full", manifestationDdsId.Value);
                    manifestation = (IManifestation) await metsRepository.GetAsync(manifestationDdsId);
                }
                else
                {
                    manifestation = manifestationInContext.Manifestation;
                }

                break;
            }

            if (manifestation == null)
            {
                throw new NullReferenceException("Manifestation cannot be null");
            }

            var accessConditions = manifestation.Sequence.Select(pf => pf.AccessCondition);
            var highest = AccessCondition.GetMostSecureAccessCondition(accessConditions);
            if (highest == AccessCondition.Open || 
                highest == AccessCondition.RequiresRegistration ||
                highest == AccessCondition.OpenWithAdvisory)
            {
                // only set this error if we think we SHOULD be able to get a work back.
                job.Error = "No work available in Catalogue API; highest access condition is " + highest;
            }
        }

        private async Task RebuildIIIF(WorkflowJob job, Work work)
        {
            // makes new IIIF in S3 for job.Identifier (the WHOLE b number, not vols)
            // Does this from the METS and catalogue info
            var start = DateTime.Now;
            var ddsId = identityService.GetIdentity(job.Identifier);
            var iiif3BuildResults = await iiifBuilder.BuildAllManifestations(ddsId, work);
            MultipleBuildResult iiif2BuildResults;
            if (iiif3BuildResults.MayBeConvertedToV2)
            {
                iiif2BuildResults = iiifBuilder.BuildLegacyManifestations(ddsId, iiif3BuildResults);
            }
            else
            {
                iiif2BuildResults = new MultipleBuildResult(job.Identifier); // empty.
            }
            
            // Now we save them all to S3.
            await WriteResultToS3(iiif3BuildResults);
            await WriteResultToS3(iiif2BuildResults);

            var packageEnd = DateTime.Now;
            job.PackageBuildTime = (long)(packageEnd - start).TotalMilliseconds;

            var failures = iiif2BuildResults.Concat(iiif3BuildResults)
                .Where(br => br.Outcome == BuildOutcome.Failure)
                .ToList();
            if (failures.Count > 0)
            {
                var builder = new StringBuilder(failures.Count * 2);
                foreach (var failed in failures)
                {
                    builder.Append(failed.Message);
                    builder.Append(',');
                }

                job.Error = builder.ToString();
            }
        }

        public async Task TraverseChemistAndDruggist()
        {
            var state = new ChemistAndDruggistState(null!);
            int counter = 0;
            var ddsId = identityService.GetIdentity(KnownIdentifiers.ChemistAndDruggist);
            await foreach (var mic in metsRepository.GetAllManifestationsInContext(ddsId))
            {
                logger.LogInformation($"Counter: {++counter}");
                var volume = state.Volumes.SingleOrDefault(v => v.Identifier == mic.VolumeIdentifier);
                if (volume == null)
                {
                    volume = new ChemistAndDruggistVolume(mic.VolumeIdentifier);
                    state.Volumes.Add(volume);
                    var volumeDdsId = identityService.GetIdentity(mic.VolumeIdentifier);
                    var metsVolume = await metsRepository.GetAsync(volumeDdsId) as ICollection;
                    // populate volume fields
                    volume.Volume = metsVolume.SectionMetadata.Number;
                    logger.LogInformation("Will parse date for VOLUME " + metsVolume.SectionMetadata.DisplayDate);
                    volume.DisplayDate = metsVolume.SectionMetadata.DisplayDate;
                    volume.NavDate = state.GetNavDate(volume.DisplayDate);
                    volume.Label = metsVolume.SectionMetadata.Title;
                    logger.LogInformation(" ");
                    logger.LogInformation("-----VOLUME-----");
                    logger.LogInformation(volume.ToString());
                }
                logger.LogInformation($"Issue {mic.IssueIdentifier}, Volume {mic.VolumeIdentifier}");
                var issue = new ChemistAndDruggistIssue(mic.IssueIdentifier);
                volume.Issues.Add(issue);
                var metsIssue = mic.Manifestation; // is this partial?
                var mods = metsIssue.SectionMetadata;
                // populate issue fields
                issue.Title = mods.Title; // like "2293"
                issue.DisplayDate = mods.DisplayDate;
                logger.LogInformation("Will parse date for ISSUE " + issue.DisplayDate);
                issue.NavDate = state.GetNavDate(issue.DisplayDate);
                issue.Month = CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(issue.NavDate.Month);
                issue.MonthNum = issue.NavDate.Month;
                issue.Year = issue.NavDate.Year;
                issue.Volume = volume.Volume;
                issue.PartOrder = mods.PartOrder;
                issue.Number = mods.Number;
                issue.Label = issue.DisplayDate;
                if (issue.Title.HasText() && issue.Title.Trim() != "-")
                {
                    issue.Label += $" (issue {issue.Title})";
                }
                // duplicate this info for CSV-isation
                issue.VolumeIdentifier = volume.Identifier;
                issue.VolumeLabel = volume.Label;
                issue.VolumeDisplayDate = volume.DisplayDate;
                issue.VolumeNavDate = volume.NavDate;
                logger.LogInformation(" ");
                logger.LogInformation("    -----Issue-----");
                logger.LogInformation(issue.ToString());
            }

            using (var writer = new StreamWriter("/home/tomcrane/git/wellcomecollection/iiif-builder/c-and-d.csv"))
            using (var csv = new CsvWriter(writer, CultureInfo.InvariantCulture))
            {
                var issues = state.Volumes.SelectMany(vol => vol.Issues);
                csv.WriteRecords(issues);
            }
            
            var partCheck = new Dictionary<int, int>();
            
            foreach (var volume in state.Volumes)
            {
                foreach (var issue in volume.Issues)
                {
                    if (!partCheck.ContainsKey(issue.PartOrder))
                    {
                        partCheck[issue.PartOrder] = 0;
                    }

                    partCheck[issue.PartOrder] = partCheck[issue.PartOrder] + 1;
                }
            }

            foreach (var kvp in partCheck)
            {
                logger.LogInformation(kvp.Key + ": " + kvp.Value);
            }
            
            
            logger.LogInformation("########### PARTS");

            logger.LogInformation("Range of parts from " + partCheck.Keys.Count + " values");
            var min = partCheck.Select(kvp => kvp.Key).Min();
            var max = partCheck.Select(kvp => kvp.Key).Max();
            logger.LogInformation("min: " + min + ", max: " + max);
            
            logger.LogInformation("parts with more than one entry: ");
            foreach (var kvp in partCheck.Where(kvp => kvp.Value > 1))
            {
                logger.LogInformation(kvp.Key + ": " + kvp.Value);
            }
            
            logger.LogInformation("########### Dates");
        }
        
        private async Task WriteResultToS3(MultipleBuildResult buildResults)
        {
            string saveId = "-";
            try
            {
                foreach (var buildResult in buildResults.Where(r => r.Outcome == BuildOutcome.Success))
                {
                    saveId = buildResult.Id;

                    // Moving this here to add at the last minute.
                    // This allows a buildResult with references to resources in other buildResults to be serialised
                    // with the @context as long as they are serialised after the referer is serialised.
                    // The one use case for this is Chemist and Druggist, where collection b19974760 contains nested
                    // collections in the top level collection (where we don't want them to have @contexts of their own)
                    // and these nested collections are also serialised to S3 in their own right (when we DO want them
                    // to have their own @contexts).
                    if (buildResult.IIIFVersion == Version.V3)
                    {
                        buildResult.IIIFResource.EnsurePresentation3Context();
                    }
                    else if (buildResult.IIIFVersion == Version.V2)
                    {
                        buildResult.IIIFResource.EnsurePresentation2Context();
                    }

                    await bucketWriter.PutIIIFJsonObjectToS3(buildResult.IIIFResource,
                        ddsOptions.PresentationContainer, buildResult.GetStorageKey(),
                        buildResult.IIIFVersion == Version.V2 ? "IIIF 2 Resource" : "IIIF 3 Resource");
                }
            }
            catch (Exception e)
            {
                buildResults.Message = $"Failed at {saveId}, {e.Message}";
                buildResults.Outcome = BuildOutcome.Failure;
            }
        }
    }
}
