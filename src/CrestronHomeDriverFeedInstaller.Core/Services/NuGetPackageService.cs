// Copyright ©2026 Neil Colvin
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using NuGet.Common;
using NuGet.Configuration;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using System.IO.Compression;

using CrestronHomeDriverFeedInstaller.Core.Abstractions;
using CrestronHomeDriverFeedInstaller.Core.Models;

namespace CrestronHomeDriverFeedInstaller.Core.Services;

public sealed class NuGetPackageService : INuGetPackageService
	{
	private static readonly string[] _requiredTags = ["crestron", "crestron-home", "driver", "pkg"];
	private const int SEARCH_PAGE_SIZE = 50;
	private const int MAX_SEARCH_PAGES = 5;

	public async Task<IReadOnlyList<PackageSearchResult>> SearchPackagesAsync (string feedUrl, string searchTerm, int take, bool onlyV1Compliant, CancellationToken cancellationToken = default, bool includePrerelease = false)
		{
		var repository = CreateRepository (feedUrl);
		var searchResource = await repository.GetResourceAsync<PackageSearchResource> (cancellationToken);
		var filter = new SearchFilter (includePrerelease);

		var acceptedResults = new List<PackageSearchResult> ();
		var seenPackages = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
		var candidateLimit = onlyV1Compliant ? take : Math.Max (take * 3, take);

		for (var pageIndex = 0; pageIndex < MAX_SEARCH_PAGES; pageIndex++)
			{
			var skip = pageIndex * SEARCH_PAGE_SIZE;
			var page = (await searchResource.SearchAsync (searchTerm, filter, skip, SEARCH_PAGE_SIZE, NullLogger.Instance, cancellationToken)).ToArray ();
			if (page.Length == 0)
				{
				break;
				}

			foreach (var metadata in page)
				{
				cancellationToken.ThrowIfCancellationRequested ();

				var versions = await GetSearchVersionsAsync (metadata, includePrerelease, cancellationToken);
				foreach (var version in versions)
					{
					var normalizedVersion = version.ToNormalizedString ();
					if (!seenPackages.Add ($"{metadata.Identity.Id}|{normalizedVersion}"))
						{
						continue;
						}

					var compliant = HasRequiredMetadata (SplitTags (metadata.Tags)) &&
						await IsV1CompliantPackageAsync (feedUrl, metadata.Identity.Id, normalizedVersion, cancellationToken);
					if (onlyV1Compliant && !compliant)
						{
						continue;
						}

					acceptedResults.Add (new PackageSearchResult
						{
						Id = metadata.Identity.Id,
						Version = normalizedVersion,
						Description = metadata.Description ?? string.Empty,
						Authors = metadata.Authors ?? string.Empty,
						DownloadCount = metadata.DownloadCount,
						HasPackageTypes = false,
						IsV1Compliant = compliant
						});
					if (acceptedResults.Count >= candidateLimit)
						{
						return acceptedResults
							.OrderBy (searchResult => searchResult.Id)
							.ThenByDescending (searchResult => NuGetVersion.Parse (searchResult.Version))
							.Take (take)
							.ToArray ();
						}
					}
				}
			}

		return acceptedResults
			.OrderBy (searchResult => searchResult.Id)
			.ThenByDescending (searchResult => NuGetVersion.Parse (searchResult.Version))
			.Take (take)
			.ToArray ();
		}

	private static async Task<IReadOnlyList<NuGetVersion>> GetSearchVersionsAsync (IPackageSearchMetadata metadata, bool includePrerelease, CancellationToken cancellationToken)
		{
		if (!includePrerelease)
			{
			return metadata.Identity.Version.IsPrerelease ? [] : [metadata.Identity.Version];
			}

		// The search response represents the latest version, and can carry both tracks in its version list.
		var versions = await metadata.GetVersionsAsync ().WaitAsync (cancellationToken);
		return versions.Select (version => version.Version)
			.Append (metadata.Identity.Version)
			.GroupBy (version => version.IsPrerelease)
			.Select (track => track.Max ()!)
			.OrderDescending ()
			.ToArray ();
		}

	public async Task<string> DownloadPackageAsync (string feedUrl, string packageId, string version, string cacheDirectory, CancellationToken cancellationToken = default)
		{
		Directory.CreateDirectory (cacheDirectory);
		NormalizeCachedPackageVersions (cacheDirectory, extractedDirectory: null, packageId);

		var packagePath = Path.Combine (cacheDirectory, $"{packageId}.{version}.nupkg");
		if (File.Exists (packagePath))
			{
			return packagePath;
			}

		var repository = CreateRepository (feedUrl);
		var downloadResource = await repository.GetResourceAsync<DownloadResource> (cancellationToken);
		var packageIdentity = new PackageIdentity (packageId, NuGetVersion.Parse (version));
		using var cache = new SourceCacheContext ();
		using var result = await downloadResource.GetDownloadResourceResultAsync (
			 packageIdentity,
			 new PackageDownloadContext (cache),
			 SettingsUtility.GetGlobalPackagesFolder (Settings.LoadDefaultSettings (root: null)),
			 NullLogger.Instance,
			 cancellationToken);

		if (result.Status != DownloadResourceResultStatus.Available || result.PackageStream is null)
			{
			throw new InvalidOperationException ($"Package '{packageId} {version}' could not be downloaded from '{feedUrl}'.");
			}

		var temporaryPath = packagePath + "." + Guid.NewGuid ().ToString ("N") + ".tmp";
		try
			{
			await using (var targetStream = File.Create (temporaryPath))
				{
				await result.PackageStream.CopyToAsync (targetStream, cancellationToken);
				await targetStream.FlushAsync (cancellationToken);
				}

			try
				{
				File.Move (temporaryPath, packagePath);
				}
			catch (IOException) when (File.Exists (packagePath))
				{
				// Another download completed before this one.
				}

			return packagePath;
			}
		finally
			{
			File.Delete (temporaryPath);
			}
		}

	public async Task<string?> GetLatestVersionAsync (string feedUrl, string packageId, CancellationToken cancellationToken = default, bool includePrerelease = false)
		{
		var repository = CreateRepository (feedUrl);
		var metadataResource = await repository.GetResourceAsync<PackageMetadataResource> (cancellationToken);
		using var cache = new SourceCacheContext
			{
			NoCache = true,
			DirectDownload = true,
			RefreshMemoryCache = true
			};
		var metadata = await metadataResource.GetMetadataAsync (packageId, includePrerelease, includeUnlisted: false, cache, NullLogger.Instance, cancellationToken);
		var latestVersion = metadata
			.Select (item => item.Identity.Version)
			.Where (version => includePrerelease || !version.IsPrerelease)
			.OrderByDescending (version => version)
			.FirstOrDefault ()?
			.ToNormalizedString ();

		if (!string.IsNullOrWhiteSpace (latestVersion))
			{
			return latestVersion;
			}

		var searchResource = await repository.GetResourceAsync<PackageSearchResource> (cancellationToken);
		var searchResults = (await searchResource.SearchAsync (packageId, new SearchFilter (includePrerelease), 0, SEARCH_PAGE_SIZE, NullLogger.Instance, cancellationToken))
			.Where (result => string.Equals (result.Identity.Id, packageId, StringComparison.OrdinalIgnoreCase))
			.ToArray ();

		return searchResults
			.Select (result => result.Identity.Version)
			.Where (version => includePrerelease || !version.IsPrerelease)
			.OrderByDescending (version => version)
			.FirstOrDefault ()?
			.ToNormalizedString ();
		}

	public Task<IReadOnlyList<CachedPackageInfo>> ListCachedPackagesAsync (string cacheDirectory, string extractedDirectory, CancellationToken cancellationToken = default)
		{
		Directory.CreateDirectory (cacheDirectory);
		Directory.CreateDirectory (extractedDirectory);
		NormalizeCachedPackageVersions (cacheDirectory, extractedDirectory, packageId: null);
		var extractedRoot = extractedDirectory;
		var extractedPackages = new Dictionary<string, string> (StringComparer.OrdinalIgnoreCase);
		if (Directory.Exists (extractedRoot))
			{
			foreach (var extractedFile in Directory.EnumerateFiles (extractedRoot, "*.pkg", SearchOption.AllDirectories))
				{
				var relativePath = Path.GetRelativePath (extractedRoot, extractedFile).Split (Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
				if (relativePath.Length >= 3)
					{
					extractedPackages[$"{relativePath[0]}|{relativePath[1]}"] = extractedFile;
					}
				}
			}

		var cachedPackages = new List<CachedPackageInfo> ();
		foreach (var packagePath in Directory.EnumerateFiles (cacheDirectory, "*.nupkg", SearchOption.TopDirectoryOnly))
			{
				cancellationToken.ThrowIfCancellationRequested ();
				using var packageArchiveReader = new PackageArchiveReader (packagePath);
				var nuspecReader = packageArchiveReader.NuspecReader;
				var packageId = nuspecReader.GetId ();
				var version = nuspecReader.GetVersion ().ToNormalizedString ();
				extractedPackages.TryGetValue ($"{packageId}|{version}", out var extractedPackagePath);

				cachedPackages.Add (new CachedPackageInfo
					{
					PackageId = packageId,
					Version = version,
					Authors = string.Join (", ", nuspecReader.GetAuthors ()),
					Description = nuspecReader.GetDescription () ?? string.Empty,
					PackageArchivePath = packagePath,
					ExtractedDriverPackagePath = extractedPackagePath
					});
			}

		return Task.FromResult<IReadOnlyList<CachedPackageInfo>> (
			cachedPackages
				.OrderBy (cachedPackage => cachedPackage.PackageId)
				.ThenByDescending (cachedPackage => NuGetVersion.Parse (cachedPackage.Version))
				.ToArray ());
		}

	public Task DeleteCachedPackageAsync (CachedPackageInfo cachedPackage, CancellationToken cancellationToken = default)
		{
		DeleteCachedPackageArtifacts (cachedPackage.PackageArchivePath, cachedPackage.ExtractedDriverPackagePath);

		return Task.CompletedTask;
		}

	private static void NormalizeCachedPackageVersions (string cacheDirectory, string? extractedDirectory, string? packageId)
		{
		if (!Directory.Exists (cacheDirectory))
			{
			return;
			}

		var cachedPackages = new List<CachedPackageInfo> ();
		foreach (var packagePath in Directory.EnumerateFiles (cacheDirectory, "*.nupkg", SearchOption.TopDirectoryOnly))
			{
			try
				{
				using var packageArchiveReader = new PackageArchiveReader (packagePath);
				var nuspecReader = packageArchiveReader.NuspecReader;
				var discoveredPackageId = nuspecReader.GetId ();
				if (!string.IsNullOrWhiteSpace (packageId)
					&& !string.Equals (discoveredPackageId, packageId, StringComparison.OrdinalIgnoreCase))
					{
					continue;
					}

				cachedPackages.Add (new CachedPackageInfo
					{
					PackageId = discoveredPackageId,
					Version = nuspecReader.GetVersion ().ToNormalizedString (),
					PackageArchivePath = packagePath,
					ExtractedDriverPackagePath = ResolveExtractedDriverPackagePath (extractedDirectory, discoveredPackageId, nuspecReader.GetVersion ().ToNormalizedString ())
					});
				}
			catch
				{
				}
			}

		foreach (var packageGroup in cachedPackages.GroupBy (cachedPackage => cachedPackage.PackageId, StringComparer.OrdinalIgnoreCase))
			{
			foreach (var track in packageGroup.GroupBy (package => NuGetVersion.Parse (package.Version).IsPrerelease))
				{
				foreach (var packageToDelete in track.OrderByDescending (package => NuGetVersion.Parse (package.Version)).Skip (1))
					{
					DeleteCachedPackageArtifacts (packageToDelete.PackageArchivePath, packageToDelete.ExtractedDriverPackagePath);
					}
				}
			}
		}

	private static string? ResolveExtractedDriverPackagePath (string? extractedDirectory, string packageId, string version)
		{
		if (string.IsNullOrWhiteSpace (extractedDirectory) || !Directory.Exists (extractedDirectory))
			{
			return null;
			}

		var extractedVersionDirectory = Path.Combine (extractedDirectory, packageId, version);
		if (!Directory.Exists (extractedVersionDirectory))
			{
			return null;
			}

		return Directory.EnumerateFiles (extractedVersionDirectory, "*.pkg", SearchOption.AllDirectories).FirstOrDefault ();
		}

	private static void DeleteCachedPackageArtifacts (string packageArchivePath, string? extractedDriverPackagePath)
		{
		if (File.Exists (packageArchivePath))
			{
			File.Delete (packageArchivePath);
			}

		if (!string.IsNullOrWhiteSpace (extractedDriverPackagePath))
			{
			var extractedVersionDirectory = Path.GetDirectoryName (extractedDriverPackagePath);
			if (!string.IsNullOrWhiteSpace (extractedVersionDirectory) && Directory.Exists (extractedVersionDirectory))
				{
				Directory.Delete (extractedVersionDirectory, recursive: true);
				}
			}
		}

	private static SourceRepository CreateRepository (string feedUrl)
		{
		var providers = Repository.Provider.GetCoreV3 ();
		return new SourceRepository (new PackageSource (feedUrl), providers);
		}

	private static bool HasRequiredMetadata (ISet<string> tags)
		{
		return _requiredTags.All (tags.Contains);
		}

	private async Task<bool> IsV1CompliantPackageAsync (string feedUrl, string packageId, string version, CancellationToken cancellationToken)
		{
		var tempRoot = Path.Combine (Path.GetTempPath (), "NugetForCrestronDrivers", "SearchValidation", packageId, version);
		Directory.CreateDirectory (tempRoot);

		var packagePath = await DownloadPackageAsync (feedUrl, packageId, version, tempRoot, cancellationToken);
		try
			{
			using var archive = ZipFile.OpenRead (packagePath);
			return PackageInspectionService.ReadManifest (archive, packageId, version) is not null;
			}
		catch (InvalidDataException)
			{
			return false;
			}
		}

	private static ISet<string> SplitTags (string? tags)
		{
		return tags?
			.Split ([' ', ';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select (tag => tag.ToLowerInvariant ())
			.ToHashSet (StringComparer.OrdinalIgnoreCase)
			?? new HashSet<string> (StringComparer.OrdinalIgnoreCase);
		}
	}
