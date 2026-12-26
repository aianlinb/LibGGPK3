using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

using LibGGPK3;
using LibGGPK3.Records;

namespace LibBundledGGPK3;

// Explicitly opted into by the official journal only. Never uses the shared record allocator.
internal sealed class OfficialIndexReplacement {
	public long OriginalLength { get; set; }
	public long OldOffset { get; set; }
	public long NewOffset { get; set; }
	public int NewLength { get; set; }
	public long ParentOffset { get; set; }
	public int PointerOffset { get; set; }
	public long RootOffset { get; set; }
	public byte[] Container { get; set; } = [];
	public byte[] Root { get; set; } = [];
	public byte[] Parent { get; set; } = [];
	public byte[] OldHeader { get; set; } = [];
	public string OriginalIndexSha256 { get; set; } = "";
	public string NextIndexSha256 { get; set; } = "";
	public string NewRecordSha256 { get; set; } = "";
	public string PlanSha256 { get; set; } = "";

	internal static OfficialIndexReplacement Prepare(FileRecord record, byte[] next) {
		var ggpk = record.Ggpk;
		var stream = ggpk.UnsafeGetStream();
		var parent = record.Parent ?? throw Invalid("Index has no parent.");
		if (record.Name != "_.index.bin" || parent.Name != "Bundles2" || parent.Parent != ggpk.Root)
			throw Invalid("Recoverable replacement is restricted to Bundles2/_.index.bin.");
		var i = Array.FindIndex(parent.Entries, entry => entry.NameHash == record.NameHash);
		if (i < 0 || parent.Entries[i].Offset != record.Offset)
			throw Invalid("Index parent reference changed.");
		var plan = new OfficialIndexReplacement {
			OriginalLength = stream.Length, OldOffset = record.Offset, NewOffset = stream.Length,
			NewLength = checked((int)(record.Length - record.DataLength) + next.Length),
			ParentOffset = parent.Offset, PointerOffset = checked((int)parent.Length - 12 * (parent.Count - i) + 4),
			RootOffset = ggpk.Root.Offset,
			Container = Read(stream, 0, checked((int)ggpk.Record.Length)),
			Root = Read(stream, ggpk.Root.Offset, checked((int)ggpk.Root.Length)),
			Parent = Read(stream, parent.Offset, checked((int)parent.Length)),
			OldHeader = Read(stream, record.Offset, checked((int)(record.Length - record.DataLength)))
		};
		plan.OriginalIndexSha256 = Hash(Read(stream, record.DataOffset, record.DataLength));
		plan.NextIndexSha256 = Hash(next);
		plan.NewRecordSha256 = Hash(plan.NewRecord(next));
		plan.PlanSha256 = plan.MetadataHash();
		return plan;
	}

	private byte[] NewRecord(byte[] next) {
		var bytes = new byte[checked(OldHeader.Length + next.Length)];
		OldHeader.CopyTo(bytes, 0);
		BinaryPrimitives.WriteInt32LittleEndian(bytes, bytes.Length);
		next.CopyTo(bytes, OldHeader.Length);
		return bytes;
	}

	internal void Write(FileRecord record, byte[] next, Action markVerified) {
		var ggpk = record.Ggpk;
		var stream = ggpk.UnsafeGetStream();
		var bytes = NewRecord(next);
		if (bytes.Length != NewLength || Hash(bytes) != NewRecordSha256 || stream.Length != OriginalLength
			|| Hash(next) != NextIndexSha256 || !StablePlan() || Container is null
			|| OriginalIndexSha256 != Hash(Read(stream, record.DataOffset, record.DataLength)))
			throw Invalid("Index replacement intent changed.");
		stream.Position = NewOffset;
		stream.Write(bytes);
		Flush(stream);
		if (stream.Length != NewOffset + NewLength || Hash(Read(stream, NewOffset, NewLength)) != NewRecordSha256)
			throw Invalid("New index record did not persist completely.");
		markVerified(); // Persist verification before the parent reference can change.
		stream.Position = ParentOffset + PointerOffset;
		stream.Write(BitConverter.GetBytes(NewOffset));
		Flush(stream);
		// The old FILE is now unreachable. Publish its FREE header before linking it into the free list.
		stream.Position = OldOffset;
		stream.Write(FreeHeader());
		Flush(stream);
		stream.Position = 20;
		stream.Write(BitConverter.GetBytes(OldOffset));
		Flush(stream);
		Sync(ggpk, NewOffset, NewLength - OldHeader.Length, true);
	}

	private byte[] FreeHeader() {
		var bytes = new byte[16];
		OldHeader.AsSpan(0, 4).CopyTo(bytes);
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), FreeRecord.Tag);
		Container.AsSpan(20, 8).CopyTo(bytes.AsSpan(8));
		return bytes;
	}

	// All reads/validation happen before the caller changes any GGPK, loose file or state.
	internal void Validate(GGPK ggpk, byte[] before, string expectedIndexSha256, string phase) {
		var stream = ggpk.UnsafeGetStream();
		if (Container is null || Root is null || Parent is null || OldHeader is null || NewRecordSha256 is null
			|| OriginalIndexSha256 is null || NextIndexSha256 is null || PlanSha256 is null || !StablePlan()
			|| Container.Length != 28 || BinaryPrimitives.ReadInt32LittleEndian(Container) != 28
			|| BinaryPrimitives.ReadInt32LittleEndian(Container.AsSpan(4)) != GGPKRecord.Tag
			|| BinaryPrimitives.ReadInt64LittleEndian(Container.AsSpan(12)) != RootOffset
			|| NewOffset != OriginalLength || OriginalLength < 28 || OldOffset < 28 || OldHeader.Length < 46
			|| NewLength < OldHeader.Length || NewLength > Array.MaxLength
			|| OldOffset > OriginalLength - OldHeader.Length - before.Length
			|| BinaryPrimitives.ReadInt32LittleEndian(OldHeader) != OldHeader.Length + before.Length
			|| BinaryPrimitives.ReadInt32LittleEndian(OldHeader.AsSpan(4)) != FileRecord.Tag
			|| ParentOffset < 28 || RootOffset < 28 || Parent.Length < 50 || Root.Length < 50
			|| ParentOffset > OriginalLength - Parent.Length || RootOffset > OriginalLength - Root.Length
			|| PointerOffset < 4 || PointerOffset > Parent.Length - 8
			|| BinaryPrimitives.ReadInt64LittleEndian(Parent.AsSpan(PointerOffset)) != OldOffset
			|| NewRecordSha256.Length != 64 || !NewRecordSha256.All(Uri.IsHexDigit)
			|| OriginalIndexSha256.Length != 64 || !OriginalIndexSha256.All(Uri.IsHexDigit)
			|| NextIndexSha256.Length != 64 || !NextIndexSha256.All(Uri.IsHexDigit)
			|| OriginalIndexSha256 != Hash(before) || NextIndexSha256 != expectedIndexSha256
			|| NewOffset > long.MaxValue - NewLength || stream.Length < OriginalLength || stream.Length > NewOffset + NewLength)
			throw Invalid("Invalid physical index replacement metadata or file length.");
		var version = BinaryPrimitives.ReadInt32LittleEndian(Container.AsSpan(8));
		var unit = version == 4 ? 4 : 2;
		var oldNameLength = BinaryPrimitives.ReadInt32LittleEndian(OldHeader.AsSpan(8));
		if (version is not (3 or 4) || OldHeader.Length != 44L + oldNameLength * (long)unit
			|| !DirectorySnapshot(Root, version, "") || !DirectorySnapshot(Parent, version, "Bundles2")
			|| OldHeader.Length != 44 + ("_.index.bin".Length + 1) * unit
			|| !(version == 4 ? System.Text.Encoding.UTF32 : System.Text.Encoding.Unicode).GetBytes("_.index.bin\0").AsSpan().SequenceEqual(OldHeader.AsSpan(44))
			|| !HasEntry(Root, TreeNode.GetNameHash("Bundles2"), ParentOffset)
			|| !HasEntry(Parent, TreeNode.GetNameHash("_.index.bin"), OldOffset, PointerOffset)
			|| Overlaps(OldOffset, OldHeader.Length + before.Length, ParentOffset, Parent.Length)
			|| Overlaps(OldOffset, OldHeader.Length + before.Length, RootOffset, Root.Length)
			|| Overlaps(ParentOffset, Parent.Length, RootOffset, Root.Length))
			throw Invalid("Physical index metadata is not the expected GGPK directory path.");
		var container = Read(stream, 0, Container.Length);
		var free = BitConverter.GetBytes(OldOffset);
		var oldFreeHead = BinaryPrimitives.ReadInt64LittleEndian(Container.AsSpan(20));
		if (oldFreeHead < 0 || oldFreeHead != 0 && (oldFreeHead < 28 || oldFreeHead > OriginalLength - 16
			|| oldFreeHead == OldOffset || oldFreeHead == ParentOffset || oldFreeHead == RootOffset))
			throw Invalid("Original GGPK free-list head is out of bounds.");
		if (oldFreeHead != 0) {
			var freeHead = Read(stream, oldFreeHead, 16);
			var freeLength = BinaryPrimitives.ReadUInt32LittleEndian(freeHead);
			var nextFree = BinaryPrimitives.ReadInt64LittleEndian(freeHead.AsSpan(8));
			if (freeLength < 16 || freeLength > OriginalLength - oldFreeHead
				|| BinaryPrimitives.ReadInt32LittleEndian(freeHead.AsSpan(4)) != FreeRecord.Tag
				|| nextFree < 0 || nextFree != 0 && (nextFree < 28 || nextFree > OriginalLength - 16
					|| nextFree == oldFreeHead || nextFree == OldOffset || nextFree == ParentOffset || nextFree == RootOffset))
				throw Invalid("Original GGPK free-list head or next link is invalid.");
		}
		if (RootOffset != BinaryPrimitives.ReadInt64LittleEndian(Container.AsSpan(12))
			|| !EqualExcept(container, Container, 20, 8) || !Torn(container.AsSpan(20, 8), Container.AsSpan(20, 8), free)
			|| !Read(stream, RootOffset, Root.Length).AsSpan().SequenceEqual(Root))
			throw Invalid("GGPK container or root changed since the transaction.");
		var parent = Read(stream, ParentOffset, Parent.Length);
		var pointer = parent.AsSpan(PointerOffset, 8);
		if (!EqualExcept(parent, Parent, PointerOffset, 8) || !Torn(pointer, BitConverter.GetBytes(OldOffset), BitConverter.GetBytes(NewOffset)))
			throw Invalid("Index parent changed since the transaction; refusing to overwrite an update.");
		var old = Read(stream, OldOffset, checked(OldHeader.Length + before.Length));
		var oldComplete = old.AsSpan(0, OldHeader.Length).SequenceEqual(OldHeader) && old.AsSpan(OldHeader.Length).SequenceEqual(before);
		var freed = Torn(old.AsSpan(0, 16), OldHeader.AsSpan(0, 16), FreeHeader())
			&& old.AsSpan(16, OldHeader.Length - 16).SequenceEqual(OldHeader.AsSpan(16)) && old.AsSpan(OldHeader.Length).SequenceEqual(before);
		var newComplete = false;
		if (stream.Length == NewOffset + NewLength) {
			var next = Read(stream, NewOffset, NewLength);
			newComplete = Hash(next) == NewRecordSha256 && Hash(next.AsSpan(OldHeader.Length)) == expectedIndexSha256;
		}
		var pointsOld = pointer.SequenceEqual(BitConverter.GetBytes(OldOffset));
		var pointsNew = pointer.SequenceEqual(BitConverter.GetBytes(NewOffset));
		if (phase == "WritingIndexUnverified") {
			if (!oldComplete || !pointsOld || !container.AsSpan().SequenceEqual(Container))
				throw Invalid("Unverified index replacement no longer has its intact original record and reference.");
			return;
		}
		if ((!oldComplete && !freed) || (!pointsOld && !newComplete) || (!oldComplete && !newComplete)
			|| (phase == "Committed" && (NextIndexSha256 != expectedIndexSha256 || !pointsNew || !newComplete || !old.AsSpan(0, 16).SequenceEqual(FreeHeader())
				|| !container.AsSpan(20, 8).SequenceEqual(free))))
			throw Invalid("Neither the expected old/new record nor its reference is safely recoverable; preserve the journal.");
		// A full-length verified/legacy record must match; a prior rollback may already have truncated it.
		if (stream.Length == NewOffset + NewLength && !newComplete)
			throw Invalid("New index record does not match the journal; refusing to overwrite an update.");
	}

	internal void Rollback(GGPK ggpk, byte[] before, string expectedIndexSha256, string phase) {
		Validate(ggpk, before, expectedIndexSha256, phase);
		var stream = ggpk.UnsafeGetStream();
		stream.Position = OldOffset;
		// Only the first 16 bytes were touched when releasing the old record. Its body stays immutable.
		stream.Write(OldHeader.AsSpan(0, 16));
		Flush(stream);
		stream.Position = 20;
		stream.Write(Container.AsSpan(20, 8));
		Flush(stream);
		stream.Position = ParentOffset + PointerOffset;
		stream.Write(BitConverter.GetBytes(OldOffset));
		Flush(stream);
		stream.SetLength(OriginalLength);
		Flush(stream);
		Sync(ggpk, OldOffset, before.Length, false);
	}

	private void Sync(GGPK ggpk, long offset, int dataLength, bool freed) {
		var parent = (DirectoryRecord)ggpk.Root["Bundles2"]!;
		var i = Array.FindIndex(parent.Entries, entry => entry.NameHash == TreeNode.GetNameHash("_.index.bin"));
		parent.Entries[i].Offset = offset;
		var record = (FileRecord)parent["_.index.bin"]!;
		record.Offset = offset;
		record.DataLength = dataLength;
		record.Length = checked((uint)(OldHeader.Length + dataLength));
		ggpk.FirstFreeRecord = freed ? (FreeRecord)ggpk.ReadRecord(OldOffset)
			: BitConverter.ToInt64(Container, 20) == 0 ? null : (FreeRecord)ggpk.ReadRecord(BitConverter.ToInt64(Container, 20));
		ggpk._SortedFreeRecords = null;
	}

	private string MetadataHash() {
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		writer.Write(OriginalLength); writer.Write(OldOffset); writer.Write(NewOffset); writer.Write(NewLength);
		writer.Write(ParentOffset); writer.Write(PointerOffset); writer.Write(RootOffset);
		foreach (var snapshot in new[] { Container, Root, Parent, OldHeader }) {
			writer.Write(snapshot.Length);
			writer.Write(snapshot);
		}
		writer.Write(OriginalIndexSha256); writer.Write(NextIndexSha256); writer.Write(NewRecordSha256);
		writer.Flush();
		return Hash(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length)));
	}
	private bool StablePlan() => PlanSha256 is not null && PlanSha256.Length == 64
		&& PlanSha256.All(Uri.IsHexDigit) && PlanSha256 == MetadataHash();
	private static bool DirectorySnapshot(byte[] bytes, int version, string name) {
		var unit = version == 4 ? 4 : 2;
		var names = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
		var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
		return BinaryPrimitives.ReadInt32LittleEndian(bytes) == bytes.Length
			&& BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) == DirectoryRecord.Tag
			&& names == name.Length + 1 && count >= 0 && 48L + names * (long)unit + count * 12L == bytes.Length
			&& (version == 4 ? System.Text.Encoding.UTF32 : System.Text.Encoding.Unicode).GetBytes(name + "\0").AsSpan().SequenceEqual(bytes.AsSpan(48, names * unit));
	}
	private static bool HasEntry(byte[] bytes, uint hash, long offset, int? pointer = null) {
		var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
		for (var i = 0; i < count; ++i) {
			var position = bytes.Length - (count - i) * 12;
			if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position)) == hash)
				return BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(position + 4)) == offset && (!pointer.HasValue || pointer == position + 4);
		}
		return false;
	}
	private static bool Overlaps(long a, int lengthA, long b, int lengthB) => a < b + lengthB && b < a + lengthA;
	private static bool EqualExcept(byte[] actual, byte[] expected, int offset, int length) =>
		actual.AsSpan(0, offset).SequenceEqual(expected.AsSpan(0, offset)) && actual.AsSpan(offset + length).SequenceEqual(expected.AsSpan(offset + length));
	private static bool Torn(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) {
		for (var i = 0; i < actual.Length; ++i)
			if (actual[i] != a[i] && actual[i] != b[i]) return false;
		return true;
	}
	private static byte[] Read(Stream stream, long offset, int length) {
		stream.Position = offset;
		var bytes = new byte[length];
		stream.ReadExactly(bytes);
		return bytes;
	}
	internal static void Flush(Stream stream) {
		if (stream is FileStream file) file.Flush(true);
		else stream.Flush();
	}
	private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
	private static InvalidDataException Invalid(string message) => new(message + " Preserve all recovery materials and stop applying patches.");
}
