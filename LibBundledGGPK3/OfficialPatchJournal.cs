using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using LibGGPK3;
using LibGGPK3.Records;

namespace LibBundledGGPK3;

internal sealed class OfficialPatchJournal {
	private sealed class Snapshot {
		public Snapshot() { }
		public required string Destination { get; set; }
		public required string SnapshotPath { get; set; }
		public required string Sha256 { get; set; }
	}

	private sealed class JournalData {
		public JournalData() { }
		public required string ContentPath { get; set; }
		public required string IndexSnapshotSha256 { get; set; }
		public required string? PreviousStateJson { get; set; }
		public required string? ExpectedIndexSha256 { get; set; }
		public required string Phase { get; set; }
		public required List<Snapshot> Snapshots { get; set; }
		public required List<string> Writes { get; set; }
		public OfficialIndexReplacement? IndexReplacement { get; set; }
	}

	private static readonly JsonSerializerOptions JsonOptions = new() {
		WriteIndented = true,
		UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
	};
	private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
	private string directory;
	private readonly JournalData data;

	private OfficialPatchJournal(string directory, JournalData data) {
		this.directory = directory;
		this.data = data;
	}

	internal static OfficialPatchJournal Create(string contentPath, string transactionDirectory, byte[] beforeIndex, string? previousStateJson) {
		contentPath = FullPath(Path.GetFullPath(contentPath));
		var stateDirectory = OfficialLooseBundlePatchState.GetStateDirectory(contentPath);
		transactionDirectory = Below(Path.Combine(stateDirectory, "transactions"), transactionDirectory);
		if (!Paths.Equals(Path.GetDirectoryName(transactionDirectory), Path.Combine(stateDirectory, "transactions")))
			throw Invalid("Transaction directory must be a direct child of transactions.");
		var hash = Hash(beforeIndex);
		if (previousStateJson is not null && !Paths.Equals(ValidateState(previousStateJson, contentPath).PatchedIndexSha256, hash))
			throw Invalid("Previous patch state does not match the index snapshot.");
		Directory.CreateDirectory(transactionDirectory);
		var journal = new OfficialPatchJournal(transactionDirectory, new() {
			ContentPath = contentPath,
			IndexSnapshotSha256 = hash,
			PreviousStateJson = previousStateJson,
			ExpectedIndexSha256 = null,
			Phase = "WritingBundles",
			Snapshots = [],
			Writes = []
		});
		if (File.Exists(Path.Combine(transactionDirectory, "transaction.json")))
			throw Invalid("Transaction journal already exists.");
		using (var output = new FileStream(Path.Combine(transactionDirectory, "index.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
			output.Write(beforeIndex);
			output.Flush(true);
		}
		journal.Save();
		return journal;
	}

	internal void Activate(string transactionDirectory) {
		transactionDirectory = Below(Path.Combine(OfficialLooseBundlePatchState.GetStateDirectory(data.ContentPath), "transactions"), transactionDirectory);
		foreach (var snapshot in data.Snapshots)
			snapshot.SnapshotPath = Path.Combine(transactionDirectory, Path.GetRelativePath(directory, snapshot.SnapshotPath));
		Save();
		Directory.Move(directory, transactionDirectory);
		directory = transactionDirectory;
	}

	internal void AddSnapshot(string destination, string snapshotPath, string sha256) {
		EnsureWritingBundles();
		destination = BundlePath(data.ContentPath, destination);
		snapshotPath = Below(directory, snapshotPath);
		if (Paths.Equals(snapshotPath, Path.Combine(directory, "index.bin")) || Paths.Equals(snapshotPath, Path.Combine(directory, "transaction.json"))
			|| data.Snapshots.Any(snapshot => Paths.Equals(snapshot.Destination, destination) || Paths.Equals(snapshot.SnapshotPath, snapshotPath))
			|| data.Writes.Contains(destination, Paths))
			throw Invalid("Snapshot is duplicated, reserved, or registered after its write intent.");
		ValidateHash(sha256);
		using (var input = new FileStream(snapshotPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) {
			if (!Paths.Equals(Convert.ToHexString(SHA256.HashData(input)), sha256))
				throw Invalid($"Loose snapshot hash mismatch: {snapshotPath}");
			input.Flush(true);
		}
		data.Snapshots.Add(new() { Destination = destination, SnapshotPath = snapshotPath, Sha256 = sha256 });
		Save();
	}

	internal void AddWrite(string path) {
		EnsureWritingBundles();
		path = BundlePath(data.ContentPath, path);
		if (data.Writes.Contains(path, Paths)) {
			Save();
			return;
		}
		if (File.Exists(path) && !data.Snapshots.Any(snapshot => Paths.Equals(snapshot.Destination, path)))
			throw Invalid($"An existing loose file requires a snapshot before its write intent: {path}");
		data.Writes.Add(path);
		Save();
	}

	internal void SetIndexIntent(byte[] nextIndex) {
		var hash = Hash(nextIndex);
		if (data.Phase != "WritingBundles" && (data.Phase != "WritingIndexUnverified" || !Paths.Equals(data.ExpectedIndexSha256, hash)))
			throw new InvalidOperationException("A transaction may write only one expected index.");
		data.ExpectedIndexSha256 = hash;
		data.Phase = "WritingIndexUnverified";
		Save();
	}

	internal void ReplaceIndex(FileRecord record, byte[] nextIndex) {
		lock (record.Ggpk.UnsafeGetStream()) {
			SetIndexIntent(nextIndex);
			if (data.IndexReplacement is not null)
				throw new InvalidOperationException("The transaction already has a physical index replacement.");
			data.IndexReplacement = OfficialIndexReplacement.Prepare(record, nextIndex);
			Save();
			data.IndexReplacement.Write(record, nextIndex, () => {
				data.Phase = "IndexVerified";
				Save();
			});
		}
	}

	internal bool RollbackIndex(GGPK ggpk, byte[] beforeIndex) {
		if (data.IndexReplacement is null)
			return false;
		data.IndexReplacement.Rollback(ggpk, beforeIndex, data.ExpectedIndexSha256!, data.Phase);
		return true;
	}

	internal void MarkCommitted() {
		if (data.Phase != "IndexVerified" || data.ExpectedIndexSha256 is null)
			throw new InvalidOperationException("An index intent is required before committing.");
		data.Phase = "Committed";
		Save();
	}

	private void EnsureWritingBundles() {
		if (data.Phase != "WritingBundles")
			throw new InvalidOperationException("Loose file intents must precede the index intent.");
	}

	private void Save() => WriteAtomic(Path.Combine(directory, "transaction.json"), JsonSerializer.Serialize(data, JsonOptions));

	internal static void WriteAtomic(string path, string text) {
		path = FullPath(Path.GetFullPath(path));
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
		using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
			output.Write(Encoding.UTF8.GetBytes(text));
			output.Flush(true);
		}
		if (File.Exists(path))
			File.Replace(temporary, path, null);
		else
			File.Move(temporary, path);
	}

	internal static bool Recover(GGPK ggpk, string contentPath) {
		try {
			return RecoverCore(ggpk, contentPath);
		} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) {
			throw Invalid("Official patch recovery stopped. Preserve all remaining journal, snapshot and backup materials; stop applying patches and retry recovery after resolving the error.", ex);
		}
	}

	private static bool RecoverCore(GGPK ggpk, string contentPath) {
		OfficialLooseBundlePatch.ValidateTarget(ggpk, contentPath);
		contentPath = FullPath(Path.GetFullPath(contentPath));
		var stateDirectory = FullPath(OfficialLooseBundlePatchState.GetStateDirectory(contentPath));
		var transactions = FullPath(Path.Combine(stateDirectory, "transactions"));
		if (!Directory.Exists(transactions))
			return false;
		var preparing = Directory.GetDirectories(transactions, ".preparing-*")
			.Where(path => Guid.TryParseExact(Path.GetFileName(path)[".preparing-".Length..], "N", out _)).ToArray();
		var directories = Directory.GetDirectories(transactions).Except(preparing, Paths).ToArray();
		if (directories.Length == 0) {
			if (preparing.Length == 0) {
				if (!Directory.EnumerateFileSystemEntries(transactions).Any()
					&& !Directory.EnumerateFileSystemEntries(stateDirectory).Any(path => !Paths.Equals(path, transactions)))
					RetireDirectory(stateDirectory, stateDirectory);
				return false;
			}
			ValidateTree(stateDirectory);
			var savedState = OfficialLooseBundlePatchState.GetStatePath(contentPath);
			if (File.Exists(savedState))
				ValidateState(File.ReadAllText(savedState), contentPath);
			else if (Directory.EnumerateFileSystemEntries(stateDirectory).Any(path => !Paths.Equals(path, transactions)))
				throw Invalid("Unactivated preparation coexists with backup materials but no patch state.");
			foreach (var staging in preparing)
				RetireDirectory(staging, stateDirectory);
			if (!File.Exists(savedState) && !Directory.EnumerateFileSystemEntries(transactions).Any())
				RetireDirectory(stateDirectory, stateDirectory);
			return false;
		}
		if (directories.Length != 1)
			throw Invalid("Multiple official patch transactions require manual recovery.");
		// Validate the entire cleanup tree, including unreferenced files, before changing any data.
		ValidateTree(stateDirectory);
		var directory = Below(transactions, directories[0]);
		var journalPath = Below(directory, Path.Combine(directory, "transaction.json"));
		var data = JsonSerializer.Deserialize<JournalData>(File.ReadAllText(journalPath), JsonOptions)
			?? throw Invalid($"Empty transaction journal: {journalPath}");
		if (!Paths.Equals(FullPath(data.ContentPath), contentPath) || data.Snapshots is null || data.Writes is null)
			throw Invalid("Invalid transaction content path or file lists.");
		ValidateHash(data.IndexSnapshotSha256);
		if (data.Phase is not ("WritingBundles" or "WritingIndex" or "WritingIndexUnverified" or "IndexVerified" or "Committed")
			|| (data.Phase == "WritingBundles") != (data.ExpectedIndexSha256 is null))
			throw Invalid("Invalid transaction phase or index intent.");
		if (data.ExpectedIndexSha256 is not null)
			ValidateHash(data.ExpectedIndexSha256);
		if ((data.Phase == "IndexVerified" && data.IndexReplacement is null)
			|| (data.IndexReplacement is not null && data.ExpectedIndexSha256 is null))
			throw Invalid("Physical index replacement is missing its index intent.");

		var indexPath = Below(directory, Path.Combine(directory, "index.bin"));
		var beforeIndex = File.ReadAllBytes(indexPath);
		if (!Paths.Equals(Hash(beforeIndex), data.IndexSnapshotSha256))
			throw Invalid("Index snapshot hash mismatch.");
		var destinations = new HashSet<string>(Paths);
		var snapshots = new HashSet<string>(Paths);
		foreach (var snapshot in data.Snapshots) {
			if (snapshot is null)
				throw Invalid("Empty loose snapshot entry.");
			snapshot.Destination = BundlePath(contentPath, snapshot.Destination);
			snapshot.SnapshotPath = Below(directory, snapshot.SnapshotPath);
			if (!destinations.Add(snapshot.Destination) || !snapshots.Add(snapshot.SnapshotPath)
				|| Paths.Equals(snapshot.SnapshotPath, indexPath) || Paths.Equals(snapshot.SnapshotPath, journalPath))
				throw Invalid("Duplicate or reserved loose snapshot entry.");
			VerifyFile(snapshot.SnapshotPath, snapshot.Sha256);
		}
		var writes = new HashSet<string>(Paths);
		foreach (var path in data.Writes)
			if (!writes.Add(BundlePath(contentPath, path)))
				throw Invalid("Duplicate loose write intent.");

		if (data.PreviousStateJson is null) {
			var originalPath = Below(stateDirectory, Path.Combine(stateDirectory, "original.index.bin"));
			if (File.Exists(originalPath))
				VerifyFile(originalPath, data.IndexSnapshotSha256);
			else if (data.Phase != "WritingBundles" || data.Writes.Count != 0)
				throw Invalid("Original index backup is missing after transaction writes began.");
		} else if (!Paths.Equals(ValidateState(data.PreviousStateJson, contentPath).PatchedIndexSha256, data.IndexSnapshotSha256))
			throw Invalid("Previous patch state does not match the index snapshot.");
		var statePath = OfficialLooseBundlePatchState.GetStatePath(contentPath);
		var currentState = File.Exists(statePath) ? ValidateState(File.ReadAllText(statePath), contentPath) : null;
		data.IndexReplacement?.Validate(ggpk, beforeIndex, data.ExpectedIndexSha256!, data.Phase);
		FileRecord? indexRecord = null;
		string currentHash;
		if (data.IndexReplacement is not null)
			currentHash = data.Phase == "Committed" ? data.ExpectedIndexSha256! : data.IndexSnapshotSha256;
		else {
			if (!ggpk.Root.TryFindNode("Bundles2/_.index.bin", out var node) || node is not FileRecord record)
				throw Invalid("Cannot find embedded Bundles2/_.index.bin for recovery.");
			indexRecord = record;
			currentHash = Hash(indexRecord.Read());
		}
		if (!Paths.Equals(currentHash, data.IndexSnapshotSha256) && !Paths.Equals(currentHash, data.ExpectedIndexSha256))
			throw Invalid("Current index matches neither the snapshot nor the intended index.");
		if (data.Phase == "Committed") {
			if (currentState is null || !Paths.Equals(currentState.PatchedIndexSha256, data.ExpectedIndexSha256)
				|| !Paths.Equals(currentHash, data.ExpectedIndexSha256))
				throw Invalid("Committed transaction does not match the current patch state and index.");
			RetireDirectory(directory, stateDirectory);
			return true;
		}

		// All journal paths, snapshots, prior/current state and index bytes have now been checked.
		foreach (var snapshot in data.Snapshots) {
			var destination = BundlePath(contentPath, snapshot.Destination);
			Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
			using var input = new FileStream(Below(directory, snapshot.SnapshotPath), FileMode.Open, FileAccess.Read, FileShare.Read);
			using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
			input.CopyTo(output);
			output.Flush(true);
		}
		foreach (var path in writes) {
			var destination = BundlePath(contentPath, path);
			if (!destinations.Contains(destination) && File.Exists(destination))
				File.Delete(destination);
		}
		if (data.IndexReplacement is not null)
			data.IndexReplacement.Rollback(ggpk, beforeIndex, data.ExpectedIndexSha256!, data.Phase);
		else
			indexRecord!.Write(beforeIndex, indexRecord.Hash);
		ggpk.Flush();
		if (ggpk.UnsafeGetStream() is FileStream stream)
			stream.Flush(true);
		else
			ggpk.UnsafeGetStream().Flush();
		if (data.PreviousStateJson is null)
			RetireDirectory(stateDirectory, stateDirectory);
		else {
			WriteAtomic(statePath, data.PreviousStateJson);
			RetireDirectory(directory, stateDirectory);
		}
		return true;
	}

	private static OfficialLooseBundlePatchState ValidateState(string json, string contentPath) {
		var state = JsonSerializer.Deserialize<OfficialLooseBundlePatchState>(json)
			?? throw Invalid("Empty patch state.");
		var stateDirectory = FullPath(OfficialLooseBundlePatchState.GetStateDirectory(contentPath));
		if (!Paths.Equals(FullPath(state.ContentPath), contentPath)
			|| !Paths.Equals(FullPath(state.GameDirectory), Path.GetDirectoryName(contentPath))
			|| !Paths.Equals(Below(stateDirectory, state.IndexBackupPath), Path.Combine(stateDirectory, "original.index.bin"))
			|| state.LooseFiles is null || state.PreExistingFiles is null || state.PreExistingBackupPaths is null)
			throw Invalid("Invalid patch state paths or file lists.");
		VerifyFile(state.IndexBackupPath, state.OriginalIndexSha256);
		ValidateHash(state.PatchedIndexSha256);
		var looseFiles = new HashSet<string>(Paths);
		foreach (var file in state.LooseFiles)
			if (!looseFiles.Add(BundlePath(contentPath, file)))
				throw Invalid("Duplicate loose file in patch state.");
		var preExisting = new HashSet<string>(Paths);
		foreach (var (file, hash) in state.PreExistingFiles) {
			if (!preExisting.Add(BundlePath(contentPath, file)))
				throw Invalid("Duplicate pre-existing file in patch state.");
			var backup = state.PreExistingBackupPaths.TryGetValue(file, out var saved) ? saved
				: Path.Combine(stateDirectory, "pre-existing", Path.GetRelativePath(Path.Combine(OfficialLooseBundlePatch.GetLooseBundlesDirectory(contentPath), "LibGGPK3"), file));
			backup = Below(stateDirectory, backup);
			if (!IsBelow(Path.Combine(stateDirectory, "pre-existing"), backup) && !IsBelow(Path.Combine(stateDirectory, "pre-existing-v2"), backup))
				throw Invalid("Pre-existing backup is outside the backup directories.");
			VerifyFile(backup, hash);
		}
		foreach (var (file, backup) in state.PreExistingBackupPaths)
			if (!preExisting.Contains(BundlePath(contentPath, file)) || !IsBelow(stateDirectory, FullPath(backup)))
				throw Invalid("Unmatched pre-existing backup in patch state.");
		return state;
	}

	private static string BundlePath(string contentPath, string path) {
		var result = Below(OfficialLooseBundlePatch.GetLooseBundlesDirectory(contentPath), path);
		if (Directory.Exists(result))
			throw Invalid($"Loose file destination is a directory: {path}");
		return result;
	}

	private static string Below(string root, string path) {
		root = FullPath(root);
		path = FullPath(path);
		if (!IsBelow(root, path))
			throw Invalid($"Recovery path is outside its permitted directory: {path}");
		return path;
	}

	private static bool IsBelow(string root, string path) {
		var relative = Path.GetRelativePath(root, path);
		return relative != "." && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
			&& !Path.IsPathRooted(relative);
	}

	private static string FullPath(string path) {
		if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
			throw Invalid("Recovery paths must be fully qualified.");
		var full = Path.GetFullPath(path);
		var root = Path.GetPathRoot(full)!;
		foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
			if (part.Length != 0 && (part.EndsWith('.') || part.EndsWith(' ') || part.Contains(':') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
				throw Invalid($"Invalid recovery path: {path}");
		for (var current = full; current is not null; current = Path.GetDirectoryName(current)) {
			try {
				if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
					throw Invalid($"Recovery path traverses a link: {path}");
			} catch (FileNotFoundException) {
			} catch (DirectoryNotFoundException) {
			}
		}
		return full;
	}

	private static void ValidateTree(string directory) {
		FullPath(directory);
		foreach (var entry in Directory.EnumerateFileSystemEntries(directory)) {
			FullPath(entry);
			if (Directory.Exists(entry))
				ValidateTree(entry);
		}
	}

	private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

	private static void ValidateHash(string hash) {
		if (hash is null || hash.Length != 64 || hash.Any(character => !Uri.IsHexDigit(character)))
			throw Invalid("Invalid SHA-256 value in recovery material.");
	}

	private static void VerifyFile(string path, string hash) {
		ValidateHash(hash);
		using var input = new FileStream(FullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
		if (!Paths.Equals(Convert.ToHexString(SHA256.HashData(input)), hash))
			throw Invalid($"Recovery backup hash mismatch: {path}");
	}

	internal void Retire() => RetireDirectory(directory, OfficialLooseBundlePatchState.GetStateDirectory(data.ContentPath));

	internal static void RetireState(string contentPath) {
		var stateDirectory = OfficialLooseBundlePatchState.GetStateDirectory(contentPath);
		if (Directory.Exists(stateDirectory))
			RetireDirectory(stateDirectory, stateDirectory);
	}

	private static void RetireDirectory(string directory, string stateDirectory) {
		// Renaming detaches completed work atomically. Interrupted cleanup cannot expose a half-deleted journal.
		directory = FullPath(directory);
		var retired = Path.Combine(Path.GetDirectoryName(stateDirectory)!, ".recovered-" + Guid.NewGuid().ToString("N"));
		FullPath(retired);
		Directory.Move(directory, retired);
		try {
			Directory.Delete(retired, true);
		} catch (IOException) {
			// Recovery has completed; any undeletable cleanup remains outside the active state directory.
		} catch (UnauthorizedAccessException) {
		}
	}

	private static InvalidDataException Invalid(string message, Exception? inner = null) =>
		new(message + " Preserve all recovery materials and stop applying patches.", inner);
}
