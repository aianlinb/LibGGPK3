using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using LibBundle3;
using LibGGPK3;
using BundleIndex = LibBundle3.Index;
using LibGGPK3.Records;

namespace LibBundledGGPK3;

/// <summary>
/// Thrown when the embedded Bundles2/_.index.bin content no longer matches what this library
/// last recorded (typically because the game updated in the meantime). Lets callers distinguish
/// "the game changed under us" from any other failure without matching an exception message.
/// </summary>
public sealed class OfficialLooseBundlePatchOutdatedException(string message) : InvalidOperationException(message);

/// <summary>
/// State and rollback data for official-client loose bundle patches.
/// </summary>
public sealed class OfficialLooseBundlePatchState {
	public string ContentPath { get; set; } = "";
	public string GameDirectory { get; set; } = "";
	public string IndexBackupPath { get; set; } = "";
	public string OriginalIndexSha256 { get; set; } = "";
	public string PatchedIndexSha256 { get; set; } = "";
	public bool Restoring { get; set; }
	public List<string> LooseFiles { get; set; } = [];
	public Dictionary<string, string> PreExistingFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
	public Dictionary<string, string> PreExistingBackupPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

	private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

	public static string GetStateDirectory(string contentPath) {
		var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(contentPath))));
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LibGGPK3", "OfficialLooseBundlePatch", key);
	}

	public static string GetStatePath(string contentPath) => Path.Combine(GetStateDirectory(contentPath), "state.json");

	public static OfficialLooseBundlePatchState? Load(string contentPath) {
		var statePath = GetStatePath(contentPath);
		if (!File.Exists(statePath))
			return null;
		try {
			var state = JsonSerializer.Deserialize<OfficialLooseBundlePatchState>(File.ReadAllText(statePath), JsonOptions)
				?? throw new InvalidDataException($"Patch state is empty: {statePath}");
			if (!Path.GetFullPath(state.ContentPath).Equals(Path.GetFullPath(contentPath), StringComparison.OrdinalIgnoreCase)
				|| string.IsNullOrEmpty(state.IndexBackupPath) || state.LooseFiles is null
				|| state.PreExistingFiles is null || state.PreExistingBackupPaths is null)
				throw new InvalidDataException("Invalid patch state fields.");
			return state;
		} catch (Exception ex) when (ex is JsonException or IOException or ArgumentException) {
			throw new InvalidDataException($"Cannot read patch state: {statePath}. Preserve all backup materials and stop patching.", ex);
		}
	}

	public void Save() {
		Directory.CreateDirectory(Path.GetDirectoryName(IndexBackupPath)!);
		OfficialPatchJournal.WriteAtomic(GetStatePath(ContentPath), JsonSerializer.Serialize(this, JsonOptions));
	}

	public void DeleteState() {
		var directory = GetStateDirectory(ContentPath);
		if (Directory.Exists(directory))
			Directory.Delete(directory, true);
	}
}

internal sealed class OfficialLooseBundleTransaction {
	public required OfficialLooseBundlePatchState State { get; init; }
	public required bool ExistingPatch { get; init; }
	public required string Directory { get; init; }
	public required string IndexSnapshotPath { get; init; }
	public required Dictionary<string, string> Snapshots { get; init; }
	public required string? PreviousStateJson { get; init; }
	public required OfficialLooseBundleFactory Factory { get; init; }
	public required List<string> CreatedBackupPaths { get; init; }
	public required OfficialPatchJournal Journal { get; init; }
}

public static class OfficialLooseBundlePatch {
	public static string GetLooseBundlesDirectory(string contentPath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(contentPath))!, "Bundles2");

	private static string GetCustomBundleDirectory(string contentPath) => Path.Combine(GetLooseBundlesDirectory(contentPath), "LibGGPK3");

	internal static void ValidateTarget(GGPK ggpk, string contentPath) {
		if (ggpk.UnsafeGetStream() is not FileStream backing
			|| !Path.GetFullPath(backing.Name).Equals(Path.GetFullPath(contentPath), StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException("Official patch transactions require a FileStream backing the matching Content.ggpk path.");
	}

	private static OfficialLooseBundleTransaction BeginTransaction(string contentPath, string looseBundlesDirectory, LibGGPK3.Records.FileRecord indexRecord, IEnumerable<string>? destinations = null) {
		ValidateTarget(indexRecord.Ggpk, contentPath);
		var factory = (indexRecord.Ggpk as BundledGGPK)?.LooseBundleFactory
			?? throw new InvalidOperationException("Official patches require a loose-bundle factory.");
		if (!Path.GetFullPath(looseBundlesDirectory).Equals(factory.LooseBundlesDirectory, StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException("The loose-bundle factory must use this Content.ggpk's Bundles2 directory.");
		var owner = (BundledGGPK)indexRecord.Ggpk;
		if (owner.IsPatchSessionInvalidated)
			throw new ObjectDisposedException(nameof(BundledGGPK), "Reopen the GGPK after a failed transaction.");
		if (OfficialPatchJournal.Recover(owner, contentPath)) {
			owner.ReloadIndex();
			indexRecord = (FileRecord)((DirectoryRecord)owner.Root["Bundles2"]!)["_.index.bin"]!;
		}
		var currentIndex = indexRecord.Read().ToArray();
		var existingState = OfficialLooseBundlePatchState.Load(contentPath);
		if (existingState?.Restoring == true)
			throw new InvalidOperationException("Finish the interrupted Restore before applying another patch.");
		if (existingState is not null && !Convert.ToHexString(SHA256.HashData(currentIndex)).Equals(existingState.PatchedIndexSha256, StringComparison.OrdinalIgnoreCase))
			throw new OfficialLooseBundlePatchOutdatedException("The embedded index changed since the previous patch. Verify the game before discarding stale patch state.");
		var stateDirectory = OfficialLooseBundlePatchState.GetStateDirectory(contentPath);
		if (existingState is null && Directory.Exists(stateDirectory) && Directory.EnumerateFileSystemEntries(stateDirectory).Any())
			throw new InvalidDataException("Unfinished patch materials exist without state. Preserve all backups and stop patching.");
		var state = existingState ?? new OfficialLooseBundlePatchState {
			ContentPath = Path.GetFullPath(contentPath),
			GameDirectory = Path.GetDirectoryName(Path.GetFullPath(contentPath))!,
			IndexBackupPath = Path.Combine(stateDirectory, "original.index.bin"),
			OriginalIndexSha256 = Convert.ToHexString(SHA256.HashData(currentIndex))
		};
		var previousStateJson = existingState is null ? null : File.ReadAllText(OfficialLooseBundlePatchState.GetStatePath(contentPath));
		factory.OwnedFiles.Clear();
		factory.RegisterOwnedFiles(state.LooseFiles.Except(state.PreExistingFiles.Keys, StringComparer.OrdinalIgnoreCase));
		factory.WrittenFiles.Clear();
		var transactionDirectory = Path.Combine(stateDirectory, "transactions", Guid.NewGuid().ToString("N"));
		var stagingDirectory = Path.Combine(stateDirectory, "transactions", ".preparing-" + Guid.NewGuid().ToString("N"));
		var snapshots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var createdBackupPaths = new List<string>();
		try {
			var journal = OfficialPatchJournal.Create(contentPath, stagingDirectory, currentIndex, previousStateJson);
			var indexSnapshotPath = Path.Combine(transactionDirectory, "index.bin");
			foreach (var file in state.LooseFiles.Concat(destinations ?? []).Distinct(StringComparer.OrdinalIgnoreCase)) {
				ValidateStateBundlePath(contentPath, file);
				if (!File.Exists(file))
					continue;
				var snapshot = Path.Combine(stagingDirectory, "loose", snapshots.Count.ToString());
				Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
				File.Copy(file, snapshot);
				snapshots.Add(file, snapshot);
				journal.AddSnapshot(file, snapshot, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(snapshot))));
				if (!state.LooseFiles.Contains(file, StringComparer.OrdinalIgnoreCase) && !state.PreExistingFiles.ContainsKey(file)) {
					var backup = Path.Combine(stateDirectory, "pre-existing-v2", Guid.NewGuid().ToString("N"));
					state.PreExistingFiles.Add(file, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
					state.PreExistingBackupPaths.Add(file, backup);
					createdBackupPaths.Add(backup);
				}
			}
			journal.Activate(transactionDirectory);
			foreach (var file in snapshots.Keys.ToArray())
				snapshots[file] = Path.Combine(transactionDirectory, Path.GetRelativePath(stagingDirectory, snapshots[file]));
			if (existingState is null) {
				var backupPath = Path.Combine(transactionDirectory, "original.index.bin");
				File.Copy(indexSnapshotPath, backupPath);
				using (var backup = new FileStream(backupPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
					backup.Flush(true);
				File.Move(backupPath, state.IndexBackupPath);
			}
			foreach (var (file, backup) in state.PreExistingBackupPaths.Where(pair => createdBackupPaths.Contains(pair.Value))) {
				Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
				File.Copy(snapshots[file], backup);
				using var saved = new FileStream(backup, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
				saved.Flush(true);
			}
			factory.Journal = journal;
			owner.RecoveredPatchTransaction = false;
			return new() {
				State = state,
				ExistingPatch = existingState is not null,
				Directory = transactionDirectory,
				IndexSnapshotPath = indexSnapshotPath,
				PreviousStateJson = previousStateJson,
				Factory = factory,
				Snapshots = snapshots,
				CreatedBackupPaths = createdBackupPaths,
				Journal = journal
			};
		} catch {
			factory.Journal = null;
			// Setup failures retain every recovery material; a later open must inspect them.
			throw;
		}
	}

	private static void Complete(OfficialLooseBundleTransaction transaction, LibGGPK3.Records.FileRecord indexRecord) {
		transaction.State.PatchedIndexSha256 = Convert.ToHexString(SHA256.HashData(indexRecord.Read()));
		transaction.State.LooseFiles = transaction.State.LooseFiles.Concat(transaction.Factory.WrittenFiles)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Where(file => File.Exists(file) && !transaction.State.PreExistingFiles.ContainsKey(file)).ToList();
		var backing = indexRecord.Ggpk.UnsafeGetStream();
		if (backing is FileStream ggpkFile)
			ggpkFile.Flush(true);
		else
			backing.Flush();
		foreach (var path in transaction.State.LooseFiles.Concat(transaction.Factory.WrittenFiles).Distinct(StringComparer.OrdinalIgnoreCase)) {
			using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
			file.Flush(true);
		}
		transaction.State.Save();
		transaction.Journal.MarkCommitted();
		transaction.Factory.Journal = null;
		// Commit is durable. A failed detach is left for startup, never rolled back as an uncommitted write.
		try { transaction.Journal.Retire(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
	}

	private static void Rollback(BundledGGPK ggpk, OfficialLooseBundleTransaction transaction, LibGGPK3.Records.FileRecord indexRecord) {
		transaction.Factory.Journal = null;
		ggpk.InvalidatePatchSession();
		var beforeIndex = File.ReadAllBytes(transaction.IndexSnapshotPath);
		if (!transaction.Journal.RollbackIndex(ggpk, beforeIndex))
			indexRecord.Write(beforeIndex, indexRecord.Hash);
		foreach (var file in transaction.Factory.WrittenFiles)
			if (!transaction.Snapshots.ContainsKey(file) && File.Exists(file))
				File.Delete(file);
		foreach (var (file, snapshot) in transaction.Snapshots) {
			Directory.CreateDirectory(Path.GetDirectoryName(file)!);
			File.Copy(snapshot, file, true);
			using var restored = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
			restored.Flush(true);
		}
		ggpk.Flush();
		if (ggpk.UnsafeGetStream() is FileStream backing)
			backing.Flush(true);
		if (!transaction.ExistingPatch)
			OfficialPatchJournal.RetireState(transaction.State.ContentPath);
		else {
			OfficialPatchJournal.WriteAtomic(OfficialLooseBundlePatchState.GetStatePath(transaction.State.ContentPath), transaction.PreviousStateJson!);
			transaction.Journal.Retire();
		}
		foreach (var backup in transaction.CreatedBackupPaths)
			if (File.Exists(backup))
				File.Delete(backup);
		CleanupCustomDirectory(transaction.State.ContentPath);
	}

	private static void ValidateStateBundlePath(string contentPath, string file) {
		var bundlesDirectory = Path.GetFullPath(GetLooseBundlesDirectory(contentPath));
		var full = Path.GetFullPath(file);
		var relative = Path.GetRelativePath(bundlesDirectory, full);
		if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
			throw new InvalidDataException($"Bundle is outside Bundles2: {file}");
	}

	private static void CleanupCustomDirectory(string contentPath) {
		var directory = GetCustomBundleDirectory(contentPath);
		if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
			Directory.Delete(directory);
	}

	/// <summary>
	/// Applies a resource-path ZIP, or a prepackaged index plus loose bundles under Bundles2.
	/// </summary>
	public static int ApplyZip(BundledGGPK ggpk, string contentPath, ZipArchive zip, Action<string>? progress = null) {
		var entries = zip.Entries.Where(e => !e.FullName.Replace('\\', '/').EndsWith('/')).ToArray();
		var indexEntries = entries.Where(e => e.FullName.Replace('\\', '/').Equals("Bundles2/_.index.bin", StringComparison.OrdinalIgnoreCase)).ToArray();
		if (indexEntries.Length == 0) {
			if (entries.Any(e => e.FullName.Replace('\\', '/').StartsWith("Bundles2/", StringComparison.OrdinalIgnoreCase)))
				throw new InvalidDataException("A bundle ZIP must contain Bundles2/_.index.bin; mixed ZIP forms are not supported.");
			return ApplyFiles(ggpk, contentPath, entries.Select(e => (e.FullName, (ReadOnlyMemory<byte>)ReadEntry(e))), progress);
		}
		using var operation = ggpk.EnterPatchOperation();
		if (indexEntries.Length != 1 || entries.Length < 2)
			throw new InvalidDataException("A prepackaged ZIP requires exactly one index and at least one bundle.");
		if (ggpk.Root["Bundles2"] is not DirectoryRecord bundles2 || bundles2["_.index.bin"] is not LibGGPK3.Records.FileRecord indexRecord)
			throw new FileNotFoundException($"Cannot find embedded Bundles2/_.index.bin in: {contentPath}");
		var looseDirectory = GetLooseBundlesDirectory(contentPath);
		var bundles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
		var bundlePathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in entries) {
			if (entry == indexEntries[0])
				continue;
			var name = entry.FullName.Replace('\\', '/');
			if (!name.StartsWith("Bundles2/", StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException($"Mixed resource/prepackaged ZIP forms are not supported: {name}");
			var relative = name["Bundles2/".Length..];
			if (!relative.EndsWith(".bundle.bin", StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException($"Invalid prepackaged bundle name: {name}");
			OfficialLooseBundleFactory.ResolveBundlePath(looseDirectory, relative);
			var canonicalRelative = relative[..^".bundle.bin".Length] + ".bundle.bin";
			var destinationRelative = canonicalRelative.Contains('/') ? canonicalRelative : $"LibGGPK3/{canonicalRelative}";
			var destination = OfficialLooseBundleFactory.ResolveBundlePath(looseDirectory, destinationRelative);
			if (!bundlePathMap.TryAdd(relative, destinationRelative))
				throw new InvalidDataException($"Duplicate bundle in ZIP: {name}");
			if (!bundles.TryAdd(destination, ReadEntry(entry)))
				throw new InvalidDataException($"Multiple ZIP bundles map to the same loose path: {destinationRelative}");
		}
		var indexData = ReadEntry(indexEntries[0]);
		// Index uses an unsafe table reader; check lengths before handing it external bytes.
		OfficialPatchValidation.ValidateIndex(indexData);
		// Read the current embedded bytes, not a possibly stale in-memory index from an earlier patch.
		var indexFactory = new IndexOnlyBundleFactory();
		using var sourceStream = new MemoryStream();
		sourceStream.Write(indexData);
		using (var current = new BundleIndex(new MemoryStream(indexRecord.Read().ToArray(), false), leaveOpen: false, parsePaths: false, indexFactory))
		using (var candidate = new BundleIndex(sourceStream, leaveOpen: true, parsePaths: false, indexFactory)) {
			var currentReferences = current.Bundles.ToArray()
				.Select(bundle => OfficialLooseBundleFactory.ResolveBundlePath(looseDirectory, bundle.Path))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
			// Snapshot the ZIP index before mutating any bundle records.
			var expectedBundles = candidate.Bundles.ToArray().Select(bundle => (
				Path: bundlePathMap.GetValueOrDefault(bundle.Path, bundle.Path), bundle.UncompressedSize)).ToArray();
			var expectedFiles = candidate.Files.Values.Select(file => (
				file.PathHash, file.BundleRecord.BundleIndex, file.Offset, file.Size)).ToArray();
			if (expectedBundles.Select(bundle => bundle.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != expectedBundles.Length)
				throw new InvalidDataException("Prepackaged bundle remapping would create duplicate index paths.");
			foreach (var bundle in candidate.Bundles.Span) {
				OfficialLooseBundleFactory.ResolveBundlePath(looseDirectory, bundle.Path);
				if (bundlePathMap.TryGetValue(bundle.Path, out var destinationRelative) && bundle.Path != destinationRelative)
					candidate.RenameBundle(bundle, destinationRelative[..^".bundle.bin".Length]);
			}
			candidate.Save(Oodle.Compressor.Invalid);
			var indexDataToWrite = sourceStream.ToArray();
			OfficialPatchValidation.ValidateIndex(indexDataToWrite);
			using var verified = new BundleIndex(new MemoryStream(indexDataToWrite, false), leaveOpen: false, parsePaths: false, indexFactory);
			if (verified.Bundles.Length != expectedBundles.Length)
				throw new InvalidDataException("Rewritten prepackaged index changed the bundle count.");
			for (var i = 0; i < expectedBundles.Length; ++i) {
				var actual = verified.Bundles.Span[i];
				if (actual.Path != expectedBundles[i].Path || actual.UncompressedSize != expectedBundles[i].UncompressedSize)
					throw new InvalidDataException("Rewritten prepackaged index changed bundle paths or uncompressed sizes beyond the requested remapping.");
			}
			if (verified.Files.Count != expectedFiles.Length)
				throw new InvalidDataException("Rewritten prepackaged index changed the file-entry count.");
			foreach (var file in expectedFiles) {
				if (!verified.Files.TryGetValue(file.PathHash, out var rewrittenFile)
					|| rewrittenFile.BundleRecord.BundleIndex != file.BundleIndex
					|| rewrittenFile.BundleRecord.Path != expectedBundles[file.BundleIndex].Path
					|| rewrittenFile.Offset != file.Offset || rewrittenFile.Size != file.Size)
					throw new InvalidDataException($"Rewritten prepackaged index changed file entry {file.PathHash:X16} beyond bundle path remapping.");
			}
			var newMissing = new List<string>();
			var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var bundle in verified.Bundles.Span) {
				var path = OfficialLooseBundleFactory.ResolveBundlePath(looseDirectory, bundle.Path);
				referenced.Add(path);
				if (bundles.TryGetValue(path, out var packagedData))
					OfficialPatchValidation.ValidateBundle(packagedData, bundle.UncompressedSize);
				else if (!currentReferences.Contains(path) && File.Exists(path))
					OfficialPatchValidation.ValidateBundle(File.ReadAllBytes(path), bundle.UncompressedSize);
				if (!bundles.ContainsKey(path) && !File.Exists(path)
					&& (!bundles2.TryFindNode(bundle.Path, out var node) || node is not FileRecord)
					&& !currentReferences.Contains(path))
					newMissing.Add(bundle.Path);
			}
			if (newMissing.Count != 0)
				throw new InvalidDataException($"Prepackaged index introduces {newMissing.Count} missing bundle reference(s):{Environment.NewLine}"
					+ string.Join(Environment.NewLine, newMissing));
			foreach (var path in bundles.Keys)
				if (!referenced.Contains(path))
					throw new InvalidDataException($"ZIP bundle is not referenced by its index: {path}");
			// All ZIP/index validation above is read-only, before even creating transaction state.
			var transaction = BeginTransaction(contentPath, looseDirectory, indexRecord, bundles.Keys);
			try {
				foreach (var (path, data) in bundles) {
					transaction.Journal.AddWrite(path);
					Directory.CreateDirectory(Path.GetDirectoryName(path)!);
					using (var output = new FileStream(path, File.Exists(path) ? FileMode.Truncate : FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
						transaction.Factory.TrackWrittenFile(path);
						output.Write(data);
					}
					progress?.Invoke(Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(contentPath))!, path));
				}
				transaction.Journal.ReplaceIndex(indexRecord, indexDataToWrite);
				ggpk.ReloadIndex();
				Complete(transaction, indexRecord);
				return bundles.Count;
			} catch {
				Rollback(ggpk, transaction, indexRecord);
				throw;
			}
		}
	}

	// Index.Save must preserve empty bundles and never touch bundle files during validation.
	private sealed class IndexOnlyBundleFactory : IBundleFactory {
		public bool CanWriteBundle(LibBundle3.Records.BundleRecord record) => false;
		public bool CanCreateBundle(string bundlePath) => false;
		public Bundle GetBundle(LibBundle3.Records.BundleRecord record) => throw new NotSupportedException();
		public Stream CreateBundle(string bundlePath) => throw new NotSupportedException();
		public bool DeleteBundle(string bundlePath) => throw new NotSupportedException();
	}

	private static byte[] ReadEntry(ZipArchiveEntry entry) {
		using var input = entry.Open();
		using var data = new MemoryStream();
		input.CopyTo(data);
		return data.ToArray();
	}

	/// <summary>
	/// Writes each (path, content) pair into the already-open <paramref name="ggpk"/>'s index and
	/// saves it. Shared by <see cref="ApplyZip"/>, <see cref="ApplyFiles"/> and <see cref="ApplyFile"/>
	/// -- callers are responsible for the surrounding transaction (Begin/Complete/Rollback).
	/// </summary>
	private static int ApplyFilesCore(BundledGGPK ggpk, IEnumerable<(string Path, ReadOnlyMemory<byte> Content)> files, Action<string>? progress) {
		var count = 0;
		foreach (var (path, content) in files) {
			if (!ggpk.Index.TryGetFile(path, out var file))
				throw new FileNotFoundException($"Could not find file in embedded index: {path}");
			file.Write(content.Span, false);
			progress?.Invoke(path);
			++count;
		}
		ggpk.Index.Save();
		return count;
	}

	/// <summary>
	/// Applies a batch of file replacements (by absolute path in the bundle index) as a single
	/// official loose-bundle patch transaction. Used for batch/directory replace UI actions.
	/// </summary>
	public static int ApplyFiles(BundledGGPK ggpk, string contentPath, IEnumerable<(string Path, ReadOnlyMemory<byte> Content)> files, Action<string>? progress = null) {
		using var operation = ggpk.EnterPatchOperation();
		if (ggpk.Root["Bundles2"] is not DirectoryRecord bundles2 || bundles2["_.index.bin"] is not LibGGPK3.Records.FileRecord indexRecord)
			throw new FileNotFoundException($"Cannot find embedded Bundles2/_.index.bin in: {contentPath}");
		var transaction = BeginTransaction(contentPath, GetLooseBundlesDirectory(contentPath), indexRecord);
		try {
			var count = ApplyFilesCore(ggpk, files, progress);
			Complete(transaction, indexRecord);
			return count;
		} catch {
			Rollback(ggpk, transaction, indexRecord);
			throw;
		}
	}

	/// <summary>
	/// Applies a batch replace of every file under <paramref name="node"/> whose relative path exists
	/// under <paramref name="directoryPath"/> on disk, as a single official loose-bundle patch
	/// transaction (same begin/commit/rollback as <see cref="ApplyFiles"/>/<see cref="ApplyZip"/>).
	/// The file matching/walking itself is delegated to <see cref="BundleIndex.Replace(LibBundle3.Nodes.ITreeNode, string, BundleIndex.FileCallback?, bool)"/>.
	/// Used by UI tools for the "replace whole folder" action.
	/// </summary>
	public static int ApplyDirectory(BundledGGPK ggpk, string contentPath, LibBundle3.Nodes.ITreeNode node, string directoryPath) {
		using var operation = ggpk.EnterPatchOperation();
		if (ggpk.Root["Bundles2"] is not DirectoryRecord bundles2 || bundles2["_.index.bin"] is not LibGGPK3.Records.FileRecord indexRecord)
			throw new FileNotFoundException($"Cannot find embedded Bundles2/_.index.bin in: {contentPath}");
		var transaction = BeginTransaction(contentPath, GetLooseBundlesDirectory(contentPath), indexRecord);
		try {
			var count = BundleIndex.Replace(node, directoryPath, saveIndex: false);
			ggpk.Index.Save();
			Complete(transaction, indexRecord);
			return count;
		} catch {
			Rollback(ggpk, transaction, indexRecord);
			throw;
		}
	}

	/// <summary>
	/// Applies a single file replacement (by its absolute path in the bundle index) as its own
	/// official loose-bundle patch transaction. Used by UI tools that replace one file at a time.
	/// </summary>
	public static void ApplyFile(BundledGGPK ggpk, string contentPath, string targetPath, ReadOnlySpan<byte> newContent) =>
		ApplyFiles(ggpk, contentPath, [(targetPath, newContent.ToArray())]);

	public static void Restore(string contentPath) {
		using var ggpk = new GGPK(contentPath);
		RestoreCore(ggpk, contentPath);
	}

	public static void Restore(BundledGGPK ggpk, string contentPath) {
		using var operation = ggpk.EnterPatchOperation();
		ValidateTarget(ggpk, contentPath);
		if (ggpk.IsPatchSessionInvalidated || ggpk.LooseBundleFactory is null
			|| !ggpk.LooseBundleFactory.LooseBundlesDirectory.Equals(GetLooseBundlesDirectory(contentPath), StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException("Reopen the matching official-client GGPK before restoring.");
		try {
			RestoreCore(ggpk, contentPath);
			ggpk.RecoveredPatchTransaction = false;
			ggpk.ReloadIndex();
		} catch (FileNotFoundException ex) when (ex.FileName == OfficialLooseBundlePatchState.GetStatePath(contentPath)) {
			throw;
		} catch (OfficialLooseBundlePatchOutdatedException) {
			throw;
		} catch {
			ggpk.InvalidatePatchSession();
			throw;
		}
	}

	private static void RestoreCore(GGPK ggpk, string contentPath) {
		ValidateTarget(ggpk, contentPath);
		var recovered = OfficialPatchJournal.Recover(ggpk, contentPath);
		if (recovered && ggpk is BundledGGPK bundled)
			bundled.ReloadIndex();
		var state = OfficialLooseBundlePatchState.Load(contentPath);
		if (state is null) {
			if (recovered || ggpk is BundledGGPK { RecoveredPatchTransaction: true })
				return;
			throw new FileNotFoundException($"No official loose-bundle patch state exists for: {contentPath}", OfficialLooseBundlePatchState.GetStatePath(contentPath));
		}
		var original = File.ReadAllBytes(state.IndexBackupPath);
		if (!Convert.ToHexString(SHA256.HashData(original)).Equals(state.OriginalIndexSha256, StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException("Original index backup hash mismatch. Preserve all backup materials and stop patching.");
		if (!ggpk.Root.TryFindNode("Bundles2/_.index.bin", out var node) || node is not FileRecord indexRecord)
			throw new FileNotFoundException($"Cannot find embedded Bundles2/_.index.bin in: {contentPath}");
		var currentHash = Convert.ToHexString(SHA256.HashData(indexRecord.Read()));
		var alreadyRestored = state.Restoring && currentHash.Equals(state.OriginalIndexSha256, StringComparison.OrdinalIgnoreCase);
		if (!alreadyRestored && !currentHash.Equals(state.PatchedIndexSha256, StringComparison.OrdinalIgnoreCase))
			throw new OfficialLooseBundlePatchOutdatedException("The embedded index changed since this patch was applied. The game may have updated; verify/restore the game, or call OfficialLooseBundlePatch.DiscardState() to clear the stale patch records, before removing loose files.");
		foreach (var file in state.LooseFiles)
			ValidateStateBundlePath(contentPath, file);
		OfficialPatchJournal? restoreJournal = null;
		if (!alreadyRestored) {
			var stateDirectory = OfficialLooseBundlePatchState.GetStateDirectory(contentPath);
			var staging = Path.Combine(stateDirectory, "transactions", ".preparing-" + Guid.NewGuid().ToString("N"));
			var active = Path.Combine(stateDirectory, "transactions", Guid.NewGuid().ToString("N"));
			restoreJournal = OfficialPatchJournal.Create(contentPath, staging, indexRecord.Read(), File.ReadAllText(OfficialLooseBundlePatchState.GetStatePath(contentPath)));
			var destinations = state.LooseFiles.Concat(state.PreExistingFiles.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
			var count = 0;
			foreach (var destination in destinations) {
				if (!File.Exists(destination))
					continue;
				var snapshot = Path.Combine(staging, "loose", (count++).ToString());
				Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
				File.Copy(destination, snapshot);
				restoreJournal.AddSnapshot(destination, snapshot, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(snapshot))));
			}
			restoreJournal.Activate(active);
			foreach (var destination in destinations)
				restoreJournal.AddWrite(destination);
		}
		state.Restoring = true;
		state.Save();
		RestorePreExistingFiles(state);
		if (!alreadyRestored)
			restoreJournal!.ReplaceIndex(indexRecord, original);
		ggpk.Flush();
		if (ggpk.UnsafeGetStream() is FileStream fileStream)
			fileStream.Flush(true);
		foreach (var file in state.LooseFiles) {
			if (File.Exists(file))
				File.Delete(file);
		}
		CleanupCustomDirectory(state.ContentPath);
		OfficialPatchJournal.RetireState(state.ContentPath);
	}

	private static void RestorePreExistingFiles(OfficialLooseBundlePatchState state) {
		foreach (var (file, hash) in state.PreExistingFiles) {
			ValidateStateBundlePath(state.ContentPath, file);
			if (!File.Exists(file) || !Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).Equals(hash, StringComparison.OrdinalIgnoreCase)) {
				var backup = state.PreExistingBackupPaths.TryGetValue(file, out var saved) ? saved
					: Path.Combine(Path.GetDirectoryName(state.IndexBackupPath)!, "pre-existing", Path.GetRelativePath(GetCustomBundleDirectory(state.ContentPath), file));
				if (!File.Exists(backup))
					throw new FileNotFoundException($"Backup for pre-existing loose bundle was not found: {backup}");
				if (!Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(backup))).Equals(hash, StringComparison.OrdinalIgnoreCase))
					throw new InvalidDataException("Pre-existing bundle backup hash mismatch. Preserve all recovery materials.");
				Directory.CreateDirectory(Path.GetDirectoryName(file)!);
				File.Copy(backup, file, true);
				using var restored = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
				restored.Flush(true);
			}
		}
	}

	/// <summary>
	/// Drops the stale patch records (loose bundle files + state) WITHOUT touching the current
	/// embedded index. Use this instead of <see cref="Restore"/> when the embedded index has
	/// changed since the patch was applied (e.g. the game updated) and <see cref="Restore"/>
	/// refuses with <see cref="OfficialLooseBundlePatchOutdatedException"/>. Never writes the old
	/// index back.
	/// </summary>
	public static void DiscardState(string contentPath) {
		var state = OfficialLooseBundlePatchState.Load(contentPath)
			?? throw new FileNotFoundException($"No official loose-bundle patch state exists for: {contentPath}");
		RestorePreExistingFiles(state);
		foreach (var file in state.LooseFiles) {
			if (File.Exists(file))
				File.Delete(file);
		}
		CleanupCustomDirectory(state.ContentPath);
		state.DeleteState();
	}
}
