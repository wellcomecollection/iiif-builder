using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Utils;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.Identifiers;

namespace Wellcome.Dds.Repositories.Identifiers
{
    /// <summary>
    /// See <see cref="IIdentityCrossCheck"/>. A narrower thing than <see cref="IIdentifierNavigator"/>'s
    /// lookup: it is given the search's answer and does not make the search again.
    ///
    /// Every result is logged in one line beginning "Identity cross-check", so that the lines can be
    /// found and counted by outcome.
    /// </summary>
    public class IdentityCrossCheck : IIdentityCrossCheck
    {
        /// <summary>
        /// How long to wait for each of the two requests. The HTTP clients' own timeout is 100 seconds.
        /// </summary>
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

        // Identifier types from the kind of system each Source names. The Folio and Axiell types are
        // here so that a migrated work is not reported as out of step.
        private static readonly string[] LibrarySystemTypes =
        {
            SourceSystems.SierraSystemNumber, SourceSystems.FolioInstance, SourceSystems.FolioInstanceHrid
        };
        private static readonly string[] ArchiveSystemTypes =
        {
            SourceSystems.CalmRecordId, SourceSystems.AxiellGuid
        };

        private readonly IIdentifiersApi identifiersApi;
        private readonly ICatalogue catalogue;
        private readonly ILogger<IdentityCrossCheck> logger;

        public const int MaxErrorLength = 300;
        public const string CancelledMessage = "cancelled before it finished";
        public const string NotEnabledMessage = "the Identifiers API is not enabled";

        /// <summary>For tests</summary>
        public TimeSpan Timeout { get; set; } = DefaultTimeout;

        public IdentityCrossCheck(
            IIdentifiersApi identifiersApi,
            ICatalogue catalogue,
            ILogger<IdentityCrossCheck> logger)
        {
            this.identifiersApi = identifiersApi;
            this.catalogue = catalogue;
            this.logger = logger;
        }

        public async Task<IdentityCrossCheckResult> Check(
            DdsIdentity identity, string? searchWorkId, CancellationToken cancellationToken = default)
        {
            var result = new IdentityCrossCheckResult(identity.PackageIdentifier) { SearchWorkId = searchWorkId };
            try
            {
                await Compare(identity, result, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The service is stopping. That is not a failure of either route, so it is not counted as one.
                result.Outcome = IdentityCrossCheckOutcome.Skipped;
                result.SkipReason = CancelledMessage;
            }
            catch (TimeoutException)
            {
                result.Outcome = IdentityCrossCheckOutcome.Error;
                result.Error = $"No answer within {Timeout.TotalSeconds} seconds";
            }
            catch (Exception ex)
            {
                // A comparison must never get in the way of whatever asked for it.
                result.Outcome = IdentityCrossCheckOutcome.Error;
                result.Error = Shortened(ex.Message);
            }
            try
            {
                Log(identity, result);
            }
            catch (Exception)
            {
                // Not even a failure to log gets in the way.
            }
            return result;
        }

        private async Task Compare(DdsIdentity identity, IdentityCrossCheckResult result, CancellationToken cancellationToken)
        {
            if (!identifiersApi.IsEnabled)
            {
                result.Outcome = IdentityCrossCheckOutcome.Skipped;
                result.SkipReason = NotEnabledMessage;
                return;
            }

            // The registry mints the METS work under "mets" with the package identifier as its value,
            // lower-cased for archive references; the lookup is not case-sensitive.
            // Neither client takes a cancellation token, so a request that is given up on is left to finish.
            var set = await identifiersApi.GetSiblingsBySourceIdentifier(SourceSystems.Mets, identity.PackageIdentifier)
                .WaitAsync(Timeout, cancellationToken);
            result.RegistryCanonicalId = set?.CanonicalId;

            Work? registryWork = null;
            if (result.RegistryCanonicalId != null)
            {
                try
                {
                    // The METS work is not public; the catalogue API redirects its id to the work it was merged into.
                    registryWork = await catalogue.GetWorkByWorkId(result.RegistryCanonicalId)
                        .WaitAsync(Timeout, cancellationToken);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    registryWork = null;
                }
            }

            if (registryWork?.Id != null)
            {
                result.RegistryWorkId = registryWork.Id;
                result.RegistryWorkIdentifierTypes = registryWork.Identifiers.AnyItems()
                    .Select(i => i.IdentifierType?.Id)
                    .Where(type => type.HasText())
                    .Select(type => type!)
                    .Distinct()
                    .ToList();
                result.SourceBorneOut = SourceIsBorneOut(identity.Source, result);
            }

            var bySearch = result.SearchWorkId.HasText();
            var byRegistry = result.RegistryWorkId.HasText();
            if (bySearch && byRegistry)
            {
                result.Outcome = result.SearchWorkId == result.RegistryWorkId
                    ? IdentityCrossCheckOutcome.Agree
                    : IdentityCrossCheckOutcome.Disagree;
            }
            else if (byRegistry)
            {
                result.Outcome = IdentityCrossCheckOutcome.RegistryOnly;
            }
            else if (bySearch)
            {
                result.Outcome = result.RegistryCanonicalId == null
                    ? IdentityCrossCheckOutcome.SearchOnlyNoRegistryRow
                    : IdentityCrossCheckOutcome.SearchOnlyNoWorkAtCanonicalId;
            }
            else
            {
                result.Outcome = IdentityCrossCheckOutcome.Neither;
            }
        }

        /// <summary>
        /// The Identifiers API client puts the whole body of a failed response in its exception, and a
        /// gateway's error page is long. The client has logged it in full already.
        /// </summary>
        private static string Shortened(string message)
        {
            var oneLine = message.ReplaceLineEndings(" ");
            return oneLine.Length <= MaxErrorLength ? oneLine : oneLine.Substring(0, MaxErrorLength) + "...";
        }

        private static bool? SourceIsBorneOut(string? source, IdentityCrossCheckResult result)
        {
            switch (source)
            {
                case Source.Sierra:
                    return result.RegistryWorkIdentifierTypes.Intersect(LibrarySystemTypes).Any();
                case Source.Calm:
                    return result.RegistryWorkIdentifierTypes.Intersect(ArchiveSystemTypes).Any();
                default:
                    return null;
            }
        }

        private void Log(DdsIdentity identity, IdentityCrossCheckResult result)
        {
            if (result.Outcome == IdentityCrossCheckOutcome.Skipped)
            {
                logger.LogDebug("Identity cross-check {Outcome} for {PackageIdentifier}: {Reason}",
                    result.Outcome, result.PackageIdentifier.LogSafe(), result.SkipReason);
                return;
            }

            // Agreement with the source borne out is the expected case. So is a package the registry
            // does not have yet: the DDS and the catalogue pipeline hear of a new bag at the same time,
            // and the pipeline may not have minted its identifier. Anything else is worth a look.
            var unremarkable = result.SourceBorneOut != false
                               && result.Outcome is (IdentityCrossCheckOutcome.Agree
                                   or IdentityCrossCheckOutcome.SearchOnlyNoRegistryRow);
            logger.Log(unremarkable ? LogLevel.Information : LogLevel.Warning,
                "Identity cross-check {Outcome} for {PackageIdentifier}: search gave {SearchWorkId}, registry gave {RegistryWorkId} (via mets canonical id {RegistryCanonicalId}); stored source {Source} borne out: {SourceBorneOut}; work identifier types: {IdentifierTypes}; error: {Error}",
                result.Outcome,
                result.PackageIdentifier.LogSafe(),
                result.SearchWorkId ?? "(none)",
                result.RegistryWorkId ?? "(none)",
                result.RegistryCanonicalId ?? "(none)",
                identity.Source,
                result.SourceBorneOut?.ToString() ?? "(not judged)",
                string.Join(", ", result.RegistryWorkIdentifierTypes),
                result.Error ?? "(none)");
        }
    }
}
