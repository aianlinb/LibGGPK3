using System.IO;
using System.Linq;

using LibBundle3;

using LibGGPK3;
using LibGGPK3.Records;

using SystemExtensions;

namespace LibBundledGGPK3;
/// <summary>
/// <see cref="GGPK"/> but also parses "Bundles2/_.index.bin" to <see cref="Index"/>
/// </summary>
public class BundledGGPK : GGPK {
	/// For processing bundles in ggpk
	public Index Index { get; private set; }
	public event System.EventHandler? IndexReloaded;

	internal void ReloadIndex() {
		var parsePaths = Index.Files.Values.Any(file => file.Path is not null);
		Index.DiscardBundleToWrite();
		if (Index.UnsafeGetStream() is OfficialIndexStream stream) {
			stream.Discard();
			stream.Dispose();
		}
		Index.Dispose();
		var record = (FileRecord)((DirectoryRecord)Root["Bundles2"]!)["_.index.bin"]!;
		Index = new(new OfficialIndexStream(record), false, parsePaths, LooseBundleFactory!);
		IndexReloaded?.Invoke(this, System.EventArgs.Empty);
	}
	public OfficialLooseBundleFactory? LooseBundleFactory { get; private set; }
	public bool IsPatchSessionInvalidated { get; private set; }
	internal bool RecoveredPatchTransaction { get; set; }
	private int patchOperationActive;

	internal System.IDisposable EnterPatchOperation() {
		if (System.Threading.Interlocked.CompareExchange(ref patchOperationActive, 1, 0) != 0)
			throw new System.InvalidOperationException("An official patch operation is already active on this GGPK instance.");
		return new PatchOperation(this);
	}

	private sealed class PatchOperation(BundledGGPK owner) : System.IDisposable {
		public void Dispose() => System.Threading.Interlocked.Exchange(ref owner.patchOperationActive, 0);
	}

	internal void InvalidatePatchSession() {
		IsPatchSessionInvalidated = true;
		Index.DiscardBundleToWrite();
		if (Index.UnsafeGetStream() is OfficialIndexStream stream) {
			stream.Discard();
			stream.Dispose();
		}
		Index.Dispose();
	}

	private Index Ctor(bool parsePathsInIndex = true, string? looseBundlesDirectory = null) {
		try {
			if (looseBundlesDirectory is not null && baseStream is FileStream backing) {
				var contentPath = backing.Name;
				var recovered = OfficialPatchJournal.Recover(this, contentPath);
				RecoveredPatchTransaction = OfficialLooseBundlePatchState.Load(contentPath) is null && recovered;
			}
			var bundles2 = Root["Bundles2"] as DirectoryRecord;
			if (bundles2 is null)
				ThrowHelper.Throw<DirectoryNotFoundException>("Cannot find directory \"Bundles2\" in the ggpk");
			var index = bundles2["_.index.bin"] as FileRecord;
			if (index is null)
				ThrowHelper.Throw<FileNotFoundException>("Cannot find file \"Bundles2/_.index.bin\" in the ggpk");
			if (looseBundlesDirectory is null)
				return new(new GGFileStream(index), false, parsePathsInIndex, new GGPKBundleFactory(this, bundles2));
			LooseBundleFactory = new OfficialLooseBundleFactory(this, bundles2, looseBundlesDirectory);
			return new(new OfficialIndexStream(index), false, parsePathsInIndex, LooseBundleFactory);
		} catch {
			Dispose();
			throw;
		}
	}

	/// <param name="filePath">Path to Content.ggpk on disk</param>
	/// <param name="parsePathsInIndex">
	/// Whether to call <see cref="Index.ParsePaths"/> automatically.
	/// <see langword="false"/> to speed up reading, but all <see cref="LibBundle3.Records.FileRecord.Path"/> in each of <see cref="Index.Files"/> of <see cref="Index"/> will be <see langword="null"/>,
	/// and <see cref="Index.Root"/> and <see cref="Index.BuildTree(Index.CreateDirectoryInstance, Index.CreateFileInstance, bool)"/> will be unable to use until you call <see cref="Index.ParsePaths"/> manually.
	/// </param>
	/// <exception cref="FileNotFoundException" />
	public BundledGGPK(string filePath, bool parsePathsInIndex = true, string? looseBundlesDirectory = null) : base(filePath) {
		Index = Ctor(parsePathsInIndex, looseBundlesDirectory);
	}
	/// <param name="stream">Stream of the Content.ggpk file</param>
	/// <param name="leaveOpen">If false, close the <paramref name="stream"/> when this instance is disposed</param>
	/// <param name="parsePathsInIndex">
	/// Whether to call <see cref="Index.ParsePaths"/> automatically.
	/// <see langword="false"/> to speed up reading, but all <see cref="LibBundle3.Records.FileRecord.Path"/> in each of <see cref="Index.Files"/> of <see cref="Index"/> will be <see langword="null"/>,
	/// and <see cref="Index.Root"/> and <see cref="Index.BuildTree(Index.CreateDirectoryInstance, Index.CreateFileInstance, bool)"/> will be unable to use until you call <see cref="Index.ParsePaths"/> manually.
	/// </param>
	/// <exception cref="FileNotFoundException" />
	public BundledGGPK(Stream stream, bool leaveOpen = false, bool parsePathsInIndex = true, string? looseBundlesDirectory = null) : base(stream, leaveOpen) {
		Index = Ctor(parsePathsInIndex, looseBundlesDirectory);
	}

#pragma warning disable CA1816
	public override void Dispose() {
		Index?.Dispose();
		base.Dispose(); // GC.SuppressFinalize(this) in here
	}
}