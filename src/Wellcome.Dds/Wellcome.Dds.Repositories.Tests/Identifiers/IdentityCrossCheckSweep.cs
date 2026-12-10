using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds.Common;
using Wellcome.Dds.Identifiers;
using Wellcome.Dds.Repositories.Catalogue;
using Wellcome.Dds.Repositories.Identifiers;
using Xunit;
using Xunit.Abstractions;

namespace Wellcome.Dds.Repositories.Tests.Identifiers;

/// <summary>
/// Not a test: a way to run the identity cross-check over every package the DDS knows, from an export
/// of the identities table, against the real Identifiers API and catalogue API. Excluded from CI by
/// the Category filter, and does nothing unless all three environment variables are set.
///
///   IDENTIFIERS_API_KEY   a key for the Identifiers API
///   IDENTITY_SWEEP_IN     a CSV with a header row and the columns
///                         package_identifier,source,storage_space,generator,catalogue_id
///                         (select ... from identities where is_package_level_identifier)
///   IDENTITY_SWEEP_OUT    where to write the results, as CSV
///
/// The stored catalogue_id stands in for the catalogue search, which is what put it there, so each
/// package costs two requests: the registry's mets row, then the catalogue redirect.
/// </summary>
[Trait("Category", "Manual")]
public class IdentityCrossCheckSweep
{
    private const int Concurrency = 4;
    private readonly ITestOutputHelper output;

    public IdentityCrossCheckSweep(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task Sweep()
    {
        var apiKey = Environment.GetEnvironmentVariable("IDENTIFIERS_API_KEY");
        var input = Environment.GetEnvironmentVariable("IDENTITY_SWEEP_IN");
        var outputPath = Environment.GetEnvironmentVariable("IDENTITY_SWEEP_OUT");
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(outputPath))
        {
            return;
        }

        var identifiersApi = new WellcomeCollectionIdentifiersApi(
            Options.Create(new IdentifiersApiOptions { ApiKey = apiKey }),
            new HttpClient(), NullLogger<WellcomeCollectionIdentifiersApi>.Instance);
        var catalogue = new WellcomeCollectionCatalogue(
            Options.Create(new DdsOptions
            {
                WellcomeCollectionApi = "https://api.wellcomecollection.org",
                ApiWorkTemplate = "https://api.wellcomecollection.org/catalogue/v2/works"
            }),
            new HttpClient(), NullLogger<WellcomeCollectionCatalogue>.Instance);
        var crossCheck = new IdentityCrossCheck(identifiersApi, catalogue, NullLogger<IdentityCrossCheck>.Instance)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        var lines = File.ReadAllLines(input).Where(l => l.Trim().Length > 0).ToArray();
        var header = lines[0].Split(',').Select(h => h.Trim().Trim('"')).ToArray();
        int Column(string name) => Array.IndexOf(header, name);
        int packageCol = Column("package_identifier"), sourceCol = Column("source"), catalogueIdCol = Column("catalogue_id");
        Assert.True(packageCol >= 0 && sourceCol >= 0 && catalogueIdCol >= 0, "The CSV needs package_identifier, source and catalogue_id columns");

        var results = new ConcurrentBag<(int row, string line, IdentityCrossCheckOutcome outcome)>();
        using var throttle = new SemaphoreSlim(Concurrency);
        var tasks = lines.Skip(1).Select(async (line, row) =>
        {
            await throttle.WaitAsync();
            try
            {
                var cells = line.Split(',').Select(c => c.Trim().Trim('"')).ToArray();
                var identity = ParsingIdentityService.Parse(cells[packageCol]);
                var parsedSource = identity.Source;
                identity.Source = cells[sourceCol]; // as stored, which is what the DDS acts on
                var storedCatalogueId = cells[catalogueIdCol];
                if (storedCatalogueId is "" or "null" or "NULL")
                {
                    storedCatalogueId = null;
                }
                var result = await crossCheck.Check(identity, storedCatalogueId);
                string Cell(string value) => "\"" + (value ?? "").Replace("\"", "'") + "\"";
                results.Add((row, string.Join(",",
                    Cell(cells[packageCol]),
                    Cell(identity.PackageIdentifier),
                    Cell(result.Outcome.ToString()),
                    Cell(result.SearchWorkId),
                    Cell(result.RegistryWorkId),
                    Cell(result.RegistryCanonicalId),
                    Cell(identity.Source),
                    Cell(parsedSource),
                    Cell(result.SourceBorneOut?.ToString()),
                    Cell(string.Join(" ", result.RegistryWorkIdentifierTypes)),
                    Cell(result.Error)), result.Outcome));
            }
            finally
            {
                throttle.Release();
            }
        }).ToArray();
        await Task.WhenAll(tasks);

        var ordered = results.OrderBy(r => r.row).ToList();
        File.WriteAllLines(outputPath, new[]
        {
            "package_identifier,parsed_package_identifier,outcome,stored_catalogue_id,registry_work_id,registry_mets_canonical_id,stored_source,parsed_source,source_borne_out,work_identifier_types,error"
        }.Concat(ordered.Select(r => r.line)));

        foreach (var group in ordered.GroupBy(r => r.outcome).OrderByDescending(g => g.Count()))
        {
            output.WriteLine($"{group.Key}: {group.Count()}");
        }
    }
}
