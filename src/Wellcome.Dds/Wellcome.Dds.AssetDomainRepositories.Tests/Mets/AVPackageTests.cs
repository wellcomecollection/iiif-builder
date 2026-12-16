using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds.AssetDomain.Mets;
using Wellcome.Dds.AssetDomainRepositories.Mets;
using Wellcome.Dds.AssetDomainRepositories.Storage.FileSystem;
using Wellcome.Dds.Common;
using Xunit;

namespace Wellcome.Dds.AssetDomainRepositories.Tests.Mets
{
    public class AVPackageTests
    {
        private readonly MetsRepository metsRepository;
        private readonly IIdentityService identityService;

        public AVPackageTests()
        {
            var fixtures = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FileSystemMetsFixtures");
            identityService = new ParsingIdentityService(new MemoryCache(new MemoryCacheOptions()));
            metsRepository = new MetsRepository(
                new FileSystemWorkStorageFactory(fixtures),
                new NullLogger<MetsRepository>(),
                Options.Create(new DdsOptions()),
                identityService);
        }

        private async Task<ICollection> Package(string identifier) =>
            (ICollection) await metsRepository.GetAsync(identityService.GetIdentity(identifier));

        [Fact]
        public async Task A_video_and_its_transcript_are_published_as_one_Manifest()
        {
            // Served as one Manifest at /presentation/b16675630; b16675630_0001 and _0002 are not served
            (await Package("b16675630")).Should().Match<ICollection>(c => AVPackage.IsPublishedAsOneManifest(c));
        }

        [Fact]
        public async Task A_multi_volume_book_is_not()
        {
            (await Package("b30777537")).Should().Match<ICollection>(c => !AVPackage.IsPublishedAsOneManifest(c));
        }

        [Fact]
        public void A_package_with_one_AV_Manifestation_is_not()
        {
            // The builder only merges when there is more than one; a lone Manifestation keeps its own identifier
            var video = A.Fake<IManifestation>();
            A.CallTo(() => video.Type).Returns("Video");
            var package = A.Fake<ICollection>();
            A.CallTo(() => package.Manifestations).Returns(new List<IManifestation> { video });

            AVPackage.IsPublishedAsOneManifest(package).Should().BeFalse();
        }

        [Theory]
        [InlineData("Video", true)]
        [InlineData("Audio", true)]
        [InlineData("Transcript", true)]
        [InlineData("Monograph", false)]
        [InlineData(null, false)]
        public void AV_types(string? type, bool expected) => AVPackage.IsAVType(type).Should().Be(expected);
    }
}
