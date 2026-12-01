// Copyright (c) Duncan Lawler. All Rights Reserved.
namespace PhotoLibrarian.Core.Services;

// The PCM packet contract, without the Media Foundation reader or application build.
internal readonly record struct DecodedSample(byte[] Data, long Timestamp, long Duration);
