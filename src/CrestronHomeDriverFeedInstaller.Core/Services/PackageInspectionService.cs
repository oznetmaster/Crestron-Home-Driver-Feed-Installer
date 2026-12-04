// Copyright ©2026 Neil Colvin
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using CrestronHomeDriverFeedInstaller.Core.Abstractions;
using CrestronHomeDriverFeedInstaller.Core.Models;
using NuGet.Versioning;

namespace CrestronHomeDriverFeedInstaller.Core.Services;

public sealed class PackageInspectionService : IPackageInspectionService
	{
	internal sealed record DriverManifest (ZipArchiveEntry Payload, string Content, string? PayloadSha256);

	public async Task<DriverPackageInfo> InspectPackageAsync (string packageId, string version, string packageArchivePath, string workingDirectory, CancellationToken cancellationToken = default)
		{
		Directory.CreateDirectory (workingDirectory);

		using var packageArchive = ZipFile.OpenRead (packageArchivePath);
		var manifest = ReadManifest (packageArchive, packageId, version);
		var pkgEntry = manifest?.Payload ?? packageArchive.Entries.FirstOrDefault (entry => entry.FullName.EndsWith (".pkg", StringComparison.OrdinalIgnoreCase));
		if (pkgEntry is null)
			{
			throw new InvalidOperationException ("The selected NuGet package does not contain a .pkg driver package.");
			}

		if (manifest?.PayloadSha256 is string expectedHash)
			{
			using var payload = pkgEntry.Open ();
			var hash = Convert.ToHexString (await SHA256.HashDataAsync (payload, cancellationToken));
			if (!hash.Equals (expectedHash, StringComparison.OrdinalIgnoreCase))
				{
				throw new InvalidDataException ("The driver payload does not match its manifest checksum.");
				}
			}

		var driverPackagePath = Path.Combine (workingDirectory, pkgEntry.Name);
		await using (var pkgStream = pkgEntry.Open ())
		await using (var output = File.Create (driverPackagePath))
			{
			await pkgStream.CopyToAsync (output, cancellationToken);
			}

		string readmeContent;
		var readmeEntry = packageArchive.Entries.FirstOrDefault (entry => entry.FullName.Equals ("README.md", StringComparison.OrdinalIgnoreCase))
			?? packageArchive.Entries.FirstOrDefault (entry => entry.FullName.EndsWith ("/README.md", StringComparison.OrdinalIgnoreCase))
			?? packageArchive.Entries.FirstOrDefault (entry => entry.FullName.Equals ("HELP.md", StringComparison.OrdinalIgnoreCase));
		if (readmeEntry is null)
			{
			readmeContent = "README.md was not found in the NuGet package.";
			}
		else
			{
			using var reader = new StreamReader (readmeEntry.Open (), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
			readmeContent = await reader.ReadToEndAsync (cancellationToken);
			}

		return new DriverPackageInfo
			{
			PackageId = packageId,
			Version = version,
			PackageArchivePath = packageArchivePath,
			DriverPackagePath = driverPackagePath,
			CrestronDriverPackageJsonContent = manifest?.Content ?? "crestron-driver-package.json was not found at the NuGet package root.",
			ReadmeContent = readmeContent,
			Entries = packageArchive.Entries.Select (entry => entry.FullName).OrderBy (name => name).ToArray ()
			};
		}

	internal static DriverManifest? ReadManifest (ZipArchive archive, string packageId, string version)
		{
		var manifests = archive.Entries.Where (entry => entry.FullName.Equals ("crestron-driver-package.json", StringComparison.OrdinalIgnoreCase)).ToArray ();
		if (manifests.Length == 0)
			{
			return null;
			}

		var payloads = archive.Entries.Where (entry => !entry.FullName.Contains ('/') && !entry.FullName.Contains ('\\') &&
			entry.FullName.EndsWith (".pkg", StringComparison.OrdinalIgnoreCase)).ToArray ();
		if (manifests.Length != 1 || manifests[0].Length > 65536 || payloads.Length != 1 ||
			archive.Entries.Any (entry => entry.FullName.StartsWith ("lib/", StringComparison.OrdinalIgnoreCase) &&
				entry.FullName.EndsWith (".dll", StringComparison.OrdinalIgnoreCase)))
			{
			throw new InvalidDataException ("The driver package must have one root manifest and one root .pkg payload.");
			}

		using var reader = new StreamReader (manifests[0].Open (), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
		var content = reader.ReadToEnd ();
		try
			{
			using var json = JsonDocument.Parse (content);
			var root = json.RootElement;
			string? Read (string field) => root.ValueKind == JsonValueKind.Object &&
				root.TryGetProperty (field, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString () : null;

			if (Read ("standardVersion") != "1.0" || Read ("packageType") != "CrestronHomeDriver" ||
				Read ("driverPlatform") != "Crestron Home" || Read ("payloadType") != "pkg" ||
				!string.Equals (Read ("payloadFile"), payloads[0].FullName, StringComparison.OrdinalIgnoreCase) ||
				!string.Equals (Read ("packageId"), packageId, StringComparison.OrdinalIgnoreCase) ||
				!NuGetVersion.TryParse (Read ("packageVersion"), out var declared) ||
				!NuGetVersion.TryParse (version, out var requested) || !VersionComparer.VersionRelease.Equals (requested, declared) ||
				!root.TryGetProperty ("containsManagedDllPayload", out var managedPayload) || managedPayload.ValueKind != JsonValueKind.False)
				{
				throw new InvalidDataException ("The driver manifest does not match the selected package, version or payload.");
				}

			var hash = Read ("payloadSha256");
			if (root.TryGetProperty ("payloadSha256", out _) && (hash?.Length != 64 || !hash.All (Uri.IsHexDigit)))
				{
				throw new InvalidDataException ("The driver manifest contains an invalid payload checksum.");
				}

			return new DriverManifest (payloads[0], content, hash);
			}
		catch (JsonException exception)
			{
			throw new InvalidDataException ("The driver package manifest is not valid JSON.", exception);
			}
		}
	}
