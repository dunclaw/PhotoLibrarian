// Copyright (c) Duncan Lawler. All Rights Reserved.
namespace PhotoLibrarian.Core.Services;

// The PCM packet contract from MediaFoundationFrameReader, without loading Media Foundation.
internal readonly record struct DecodedSample(byte[] Data, long Timestamp, long Duration);
