using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

using LibBundle3;

namespace LibBundledGGPK3;

internal static class OfficialPatchValidation {
	internal static byte[] ValidateBundle(byte[] data, int? expectedSize = null) {
		if (data.Length < 60)
			throw new InvalidDataException("Truncated bundle header.");
		var header = data.AsSpan();
		var size = BinaryPrimitives.ReadInt32LittleEndian(header);
		var compressedSize = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
		var headerSize = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
		var compressor = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
		var longSize = BinaryPrimitives.ReadInt64LittleEndian(header[20..]);
		var longCompressedSize = BinaryPrimitives.ReadInt64LittleEndian(header[28..]);
		var chunks = BinaryPrimitives.ReadInt32LittleEndian(header[36..]);
		var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(header[40..]);
		if (size < 0 || size > Array.MaxLength || compressedSize < 0 || longSize != size || longCompressedSize != compressedSize
			|| chunks < 0 || chunkSize <= 0 || chunkSize > Array.MaxLength || (uint)compressor > (uint)Oodle.Compressor.Leviathan
			|| (size == 0 ? compressedSize != 0 : compressedSize == 0)
			|| chunks != (size + (long)chunkSize - 1) / chunkSize || headerSize != 48L + chunks * 4L
			|| 12L + headerSize > data.Length || 12L + headerSize + compressedSize != data.Length)
			throw new InvalidDataException("Invalid bundle header lengths.");
		if (expectedSize.HasValue && expectedSize.Value != size)
			throw new InvalidDataException("Bundle size does not match its index record.");
		if (size == 0)
			return [];

		int chunkBound;
		try {
			var largestChunk = Math.Min(chunkSize, size);
			Oodle.Initialize(new() { ChunkSize = largestChunk, Compressor = (Oodle.Compressor)compressor, EnableCompressing = false });
			chunkBound = Oodle.GetCompressedBufferSize(largestChunk);
		} catch (Exception ex) when (ex is ArgumentException or OverflowException) {
			throw new InvalidDataException("Invalid bundle chunk size or compressor.", ex);
		}
		long compressedTotal = 0;
		for (var i = 0; i < chunks; ++i) {
			var length = BinaryPrimitives.ReadInt32LittleEndian(header[(60 + i * 4)..]);
			if (length <= 0 || length > chunkBound)
				throw new InvalidDataException("Invalid bundle chunk length.");
			compressedTotal += length;
		}
		if (compressedTotal != compressedSize)
			throw new InvalidDataException("Bundle chunk sizes do not match its compressed size.");

		var payload = new byte[size];
		var inputOffset = 12 + headerSize;
		var outputOffset = 0;
		for (var i = 0; i < chunks; ++i) {
			var length = BinaryPrimitives.ReadInt32LittleEndian(header[(60 + i * 4)..]);
			var outputSize = Math.Min(chunkSize, size - outputOffset);
			if (Oodle.Decompress(header.Slice(inputOffset, length), payload.AsSpan(outputOffset, outputSize)) != outputSize)
				throw new InvalidDataException($"Failed to decompress bundle chunk {i} completely.");
			inputOffset += length;
			outputOffset += outputSize;
		}
		if (outputOffset != size)
			throw new InvalidDataException("Incomplete bundle payload.");
		return payload;
	}

	internal static byte[] ValidateIndex(byte[] data) {
		var indexData = ValidateBundle(data);
		using var stream = new MemoryStream(indexData, false);
		using var reader = new BinaryReader(stream, Encoding.UTF8, true);
		int Count(int recordSize) {
			if (stream.Length - stream.Position < 4)
				throw new InvalidDataException("Truncated index table count.");
			var count = reader.ReadInt32();
			if (count < 0 || count > (stream.Length - stream.Position) / recordSize)
				throw new InvalidDataException("Truncated index table.");
			return count;
		}
		var sizes = new int[Count(8)];
		for (var i = 0; i < sizes.Length; ++i) {
			if (stream.Length - stream.Position < 4)
				throw new InvalidDataException("Truncated index bundle name length.");
			var length = reader.ReadInt32();
			if (length <= 0 || length > stream.Length - stream.Position - 4)
				throw new InvalidDataException("Invalid index bundle name length.");
			stream.Position += length;
			sizes[i] = reader.ReadInt32();
			if (sizes[i] < 0)
				throw new InvalidDataException("Negative bundle size in index.");
		}
		var files = Count(20);
		for (var i = 0; i < files; ++i) {
			reader.ReadUInt64();
			var bundleId = reader.ReadInt32();
			var offset = reader.ReadInt32();
			var length = reader.ReadInt32();
			if ((uint)bundleId >= (uint)sizes.Length || offset < 0 || length < 0 || offset + (long)length > sizes[bundleId])
				throw new InvalidDataException("Invalid file range in index.");
		}
		var directories = Count(20);
		if (directories == 0)
			throw new InvalidDataException("Index has no directory table.");
		var directoryTable = (int)stream.Position;
		stream.Position += directories * 20L;
		if (stream.Position == stream.Length)
			throw new InvalidDataException("Index has no directory bundle.");
		var directoryData = ValidateBundle(indexData.AsSpan((int)stream.Position).ToArray());
		stream.Position = directoryTable;
		for (var i = 0; i < directories; ++i) {
			reader.ReadUInt64();
			var offset = reader.ReadInt32();
			var size = reader.ReadInt32();
			var recursiveSize = reader.ReadInt32();
			if (offset < 0 || size < 0 || recursiveSize < size || offset + (long)recursiveSize > directoryData.Length)
				throw new InvalidDataException("Invalid directory range in index.");
			var end = offset + size;
			while (offset < end) {
				if (end - offset < 4)
					throw new InvalidDataException("Truncated directory path reference.");
				var reference = BinaryPrimitives.ReadInt32LittleEndian(directoryData.AsSpan(offset, 4));
				offset += 4;
				if (reference < 0)
					throw new InvalidDataException("Negative directory path reference.");
				if (reference == 0)
					continue;
				var length = directoryData.AsSpan(offset, end - offset).IndexOf((byte)0);
				if (length < 0)
					throw new InvalidDataException("Unterminated directory path name.");
				offset += length + 1;
			}
		}
		return indexData;
	}
}
