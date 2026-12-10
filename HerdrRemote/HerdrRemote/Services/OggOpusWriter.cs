using System.Buffers.Binary;
using Concentus;
using Concentus.Enums;

namespace HerdrRemote.Services;

// Compresses mono 16-bit PCM to Opus and writes it as an Ogg Opus stream (RFC 7845): the OpusHead and OpusTags pages, then
// one page per second of 20 ms packets, ending with a page flagged end-of-stream whose position trims the encoder's padding.
// The managed Concentus encoder is the same on iOS and Android. Not thread-safe; the caller serializes Write and Finish.
// Made without a bitrate it compresses nothing: it writes packets another writer already compressed (WritePacket), so a
// piece of a recording is sent without compressing it again.
internal sealed class OggOpusWriter
{
	// Ogg positions count 48 kHz samples whatever the input rate.
	private const int GranuleRate = 48000;
	// Opus frames of 20 ms; a page holds one second of them.
	private const int FramesPerSecond = 50;
	private const int PacketsPerPage = FramesPerSecond;
	// The largest Opus packet of one frame (RFC 6716).
	private const int MaxPacketBytes = 1275;
	// An Ogg page (RFC 3533): a 27-byte header, then one length byte for each of at most 255 segments of at most 255 bytes;
	// a packet ends at the first segment shorter than that.
	private const int HeaderBytes = 27;
	private const int MaxSegments = 255;
	private const int SegmentBytes = 255;
	// Header-type flags of the first and the last page of a stream.
	private const byte FirstPage = 2;
	private const byte LastPage = 4;
	private static readonly uint[] Crc = BuildCrc();

	private readonly Stream _output;
	private readonly IOpusEncoder? _encoder;
	private readonly short[] _frame;
	private readonly int _granulesPerSample;
	private readonly int _preSkip;
	private readonly byte[] _packet = new byte[MaxPacketBytes];
	private readonly byte[] _page = new byte[HeaderBytes + MaxSegments + MaxSegments * SegmentBytes];
	private readonly byte[] _segments = new byte[MaxSegments];
	private readonly int _serial = Random.Shared.Next();
	private int _frameFill;
	private int _segmentCount;
	private int _bodyBytes;
	private int _packets;
	private int _sequence;
	private long _inputSamples;
	private long _encodedGranules;

	// Receives each compressed packet as it is made; the span is valid only during the call.
	internal delegate void PacketHandler(ReadOnlySpan<byte> packet);
	public PacketHandler? Packet;

	public OggOpusWriter(Stream output, int sampleRate, int bitrate = 0)
	{
		_output = output;
		_frame = new short[sampleRate / FramesPerSecond];
		_granulesPerSample = GranuleRate / sampleRate;
		if (bitrate > 0)
		{
			OpusCodecFactory.AttemptToUseNativeLibrary = false;
			_encoder = OpusCodecFactory.CreateEncoder(sampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
			_encoder.Bitrate = bitrate;
			_preSkip = _encoder.Lookahead * _granulesPerSample;
		}
		// Without an encoder the pre-skip stays zero: packets taken from the middle of another stream are not trimmed.
		// OpusHead (RFC 7845, 19 bytes): the name, version 1, one channel, pre-skip, input rate; gain and mapping stay zero.
		Span<byte> head = stackalloc byte[19];
		"OpusHead"u8.CopyTo(head);
		head[8] = 1;
		head[9] = 1;
		BinaryPrimitives.WriteUInt16LittleEndian(head[10..], (ushort)_preSkip);
		BinaryPrimitives.WriteUInt32LittleEndian(head[12..], (uint)sampleRate);
		AddPacket(head);
		WritePage(FirstPage, 0);
		// OpusTags (16 bytes): the name, an empty vendor string and no comments.
		Span<byte> tags = stackalloc byte[16];
		"OpusTags"u8.CopyTo(tags);
		AddPacket(tags);
		WritePage(0, 0);
	}

	public void Write(ReadOnlySpan<short> samples)
	{
		_inputSamples += samples.Length;
		while (samples.Length > 0)
		{
			int take = Math.Min(samples.Length, _frame.Length - _frameFill);
			samples[..take].CopyTo(_frame.AsSpan(_frameFill));
			_frameFill += take;
			samples = samples[take..];
			if (_frameFill == _frame.Length) { EncodeFrame(); }
		}
	}

	// Pads with silence until the encoder has put out every input sample, then writes the last page. The stream stays open.
	public void Finish()
	{
		long end = _encoder is null ? _encodedGranules : _preSkip + _inputSamples * _granulesPerSample;
		while (_encodedGranules < end)
		{
			_frame.AsSpan(_frameFill).Clear();
			EncodeFrame();
		}
		WritePage(LastPage, end);
		_output.Flush();
	}

	private void EncodeFrame()
	{
		_frameFill = 0;
		int length = _encoder!.Encode(_frame, _frame.Length, _packet, _packet.Length);
		WritePacket(_packet.AsSpan(0, length));
		Packet?.Invoke(_packet.AsSpan(0, length));
	}

	// One packet of one 20 ms frame, already compressed.
	public void WritePacket(ReadOnlySpan<byte> packet)
	{
		if (_packets == PacketsPerPage || _segmentCount + MaxPacketBytes / SegmentBytes + 1 > MaxSegments) { WritePage(0, _encodedGranules); }
		AddPacket(packet);
		_encodedGranules += _frame.Length * _granulesPerSample;
	}

	private void AddPacket(ReadOnlySpan<byte> packet)
	{
		int left = packet.Length;
		while (left >= SegmentBytes)
		{
			_segments[_segmentCount++] = SegmentBytes;
			left -= SegmentBytes;
		}
		_segments[_segmentCount++] = (byte)left;
		packet.CopyTo(_page.AsSpan(HeaderBytes + MaxSegments + _bodyBytes));
		_bodyBytes += packet.Length;
		_packets++;
	}

	private void WritePage(byte flags, long granule)
	{
		// The header ends where the body starts, so the page is one run of bytes. Its fields: the name, version 0, flags,
		// position (8 bytes), stream serial (4), page number (4), checksum (4, zero while it is computed), segment count.
		Span<byte> header = _page.AsSpan(MaxSegments - _segmentCount, HeaderBytes + _segmentCount);
		"OggS"u8.CopyTo(header);
		header[4] = 0;
		header[5] = flags;
		BinaryPrimitives.WriteInt64LittleEndian(header[6..], granule);
		BinaryPrimitives.WriteInt32LittleEndian(header[14..], _serial);
		BinaryPrimitives.WriteInt32LittleEndian(header[18..], _sequence++);
		BinaryPrimitives.WriteUInt32LittleEndian(header[22..], 0);
		header[26] = (byte)_segmentCount;
		_segments.AsSpan(0, _segmentCount).CopyTo(header[HeaderBytes..]);
		Span<byte> page = _page.AsSpan(MaxSegments - _segmentCount, HeaderBytes + _segmentCount + _bodyBytes);
		uint crc = 0;
		foreach (byte b in page) { crc = (crc << 8) ^ Crc[(crc >> 24) ^ b]; }
		BinaryPrimitives.WriteUInt32LittleEndian(header[22..], crc);
		_output.Write(page);
		_segmentCount = 0;
		_bodyBytes = 0;
		_packets = 0;
	}

	// Ogg's checksum: CRC-32 with polynomial 0x04C11DB7, no reflection, zero start value; one table entry per byte value.
	private static uint[] BuildCrc()
	{
		uint[] table = new uint[256];
		for (uint i = 0; i < 256; i++)
		{
			uint r = i << 24;
			for (int bit = 0; bit < 8; bit++) { r = (r & 0x80000000) != 0 ? (r << 1) ^ 0x04C11DB7 : r << 1; }
			table[i] = r;
		}
		return table;
	}
}
