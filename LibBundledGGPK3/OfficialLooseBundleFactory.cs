using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Intrinsics;

using LibBundle3;
using LibBundle3.Records;
using LibGGPK3;
using LibGGPK3.Records;

namespace LibBundledGGPK3;

internal sealed class OfficialIndexStream(LibGGPK3.Records.FileRecord record) : GGFileStream(record) {
	private readonly Vector256<byte> originalHash = record.Hash;
	private bool disposed;
	public override bool CanRead => !disposed && base.CanRead;
	public override bool CanWrite => !disposed && base.CanWrite;

	internal void Discard() {
		Modified = false;
		_Buffer?.Dispose();
		_Buffer = null;
		_Position = 0;
	}

	protected override void Dispose(bool disposing) {
		if (disposed)
			return;
		base.Dispose(disposing);
		disposed = true;
	}

	public override void Flush() {
		if (!Modified || _Buffer is null)
			return;
		var data = _Buffer.ToArray();
		var journal = (Record.Ggpk as BundledGGPK)?.LooseBundleFactory?.Journal;
		if (journal is not null)
			journal.ReplaceIndex(Record, data);
		else
			Record.Write(data, originalHash);
		var backing = Record.Ggpk.UnsafeGetStream();
		if (backing is FileStream file)
			file.Flush(true);
		else
			backing.Flush();
		Modified = false;
	}
}

/// <summary>
/// Reads original bundles from Content.ggpk and writes changed bundles to loose Bundles2 files.
/// </summary>
public sealed class OfficialLooseBundleFactory(GGPK ggpk, DirectoryRecord bundles2, string looseBundlesDirectory) : IBundleFactory {
	private readonly GGPKBundleFactory embedded = new(ggpk, bundles2);

	public string LooseBundlesDirectory { get; } = Path.GetFullPath(looseBundlesDirectory);
	public string OwnedBundlesDirectory { get; } = Path.Combine(Path.GetFullPath(looseBundlesDirectory), "LibGGPK3");
	public HashSet<string> OwnedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
	public HashSet<string> WrittenFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
	internal OfficialPatchJournal? Journal { get; set; }

	private string GetLoosePath(string bundlePath) => ResolveBundlePath(LooseBundlesDirectory, bundlePath);

	internal static string ResolveBundlePath(string directory, string bundlePath) {
		var parts = bundlePath.Replace('\\', '/').Split('/');
		if (!bundlePath.EndsWith(".bundle.bin", StringComparison.OrdinalIgnoreCase) || parts.Length == 0
			|| Array.Exists(parts, part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')
				|| part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':')))
			throw new InvalidDataException($"Invalid bundle path: {bundlePath}");
		var path = Path.GetFullPath(directory);
		foreach (var part in parts) {
			if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
				throw new InvalidDataException($"Bundle path traverses a link: {bundlePath}");
			path = Path.Combine(path, part);
		}
		if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
			throw new InvalidDataException($"Bundle path is a link: {bundlePath}");
		return path;
	}

	internal void RegisterOwnedFiles(IEnumerable<string> files) {
		foreach (var file in files) {
			ResolveBundlePath(LooseBundlesDirectory, Path.GetRelativePath(LooseBundlesDirectory, file));
			OwnedFiles.Add(Path.GetFullPath(file));
		}
	}

	internal void TrackWrittenFile(string path) {
		path = ResolveBundlePath(LooseBundlesDirectory, Path.GetRelativePath(LooseBundlesDirectory, path));
		OwnedFiles.Add(path);
		WrittenFiles.Add(path);
	}

	public bool CanWriteBundle(BundleRecord record) => OwnedFiles.Contains(GetLoosePath(record.Path));

	public bool CanCreateBundle(string bundlePath) {
		var path = GetLoosePath(bundlePath);
		return !File.Exists(path) && !Directory.Exists(path);
	}

	public Bundle GetBundle(BundleRecord record) {
		var loosePath = GetLoosePath(record.Path);
		if (File.Exists(loosePath))
			return new Bundle(loosePath, record);
		return embedded.GetBundle(record);
	}

	public Stream CreateBundle(string bundlePath) {
		var path = GetLoosePath(bundlePath);
		if (!CanCreateBundle(bundlePath))
			throw new IOException($"Refusing to overwrite a pre-existing loose bundle: {path}");
		Journal?.AddWrite(path);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
		try {
			TrackWrittenFile(path);
			return stream;
		} catch {
			stream.Dispose();
			File.Delete(path);
			throw;
		}
	}

	public bool DeleteBundle(string bundlePath) {
		var path = GetLoosePath(bundlePath);
		if (!File.Exists(path) || !OwnedFiles.Contains(path))
			return false;
		File.Delete(path);
		OwnedFiles.Remove(Path.GetFullPath(path));
		return true;
	}
}
