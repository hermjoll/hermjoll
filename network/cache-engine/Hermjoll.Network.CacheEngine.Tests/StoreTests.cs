using System.Buffers.Binary;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Isa.Model;
using Xunit;

namespace Hermjoll.Network.CacheEngine.Tests;

public sealed class StoreTests
{
    [Fact]
    public void AllSixObjectKinds_RoundTripDeterministically_WithDomainSeparation()
    {
        var payload = new byte[128];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i * 7 + 3);
        }

        var leaf = HermjollObject.CreateRawLeaf(payload);
        var decodedLeaf = HermjollObjectCodec.Decode(leaf.RawEnvelope.Span, leaf.Hash);
        Assert.Equal(leaf.Hash, decodedLeaf.Hash);
        Assert.Equal(ObjectKind.RawLeaf, decodedLeaf.Header.Kind);
        Assert.True(leaf.RawEnvelope.Span.SequenceEqual(decodedLeaf.RawEnvelope.Span));

        // Domain separation: identical body bytes in CodeBundle MUST produce distinct ContentHash.
        var codeBundle = HermjollObject.CreateCodeBundle([], payload, lbcFormatVersion: 1);
        Assert.NotEqual(leaf.Hash, codeBundle.Hash);
        Assert.Equal(ObjectKind.CodeBundle, HermjollObjectCodec.Decode(codeBundle.RawEnvelope.Span, codeBundle.Hash).Header.Kind);

        var branch = HermjollObject.CreateMerkleBranch(
            [new BranchEntry(leaf.Hash, leaf.Header.LogicalSize)],
            ChunkerProfile.Fixed4KiB);
        var decodedBranch = HermjollObjectCodec.Decode(branch.RawEnvelope.Span, branch.Hash);
        Assert.Equal(ObjectKind.MerkleBranch, decodedBranch.Header.Kind);
        Assert.Equal(leaf.Header.LogicalSize, decodedBranch.Header.LogicalSize);
        Assert.Single(decodedBranch.BranchEntries.ToArray());

        var structNode = HermjollObject.CreateStructNode([leaf.Hash, codeBundle.Hash], payload.AsSpan(0, 16), schemaTag: 0x1234);
        var decodedStruct = HermjollObjectCodec.Decode(structNode.RawEnvelope.Span, structNode.Hash);
        Assert.Equal(2, decodedStruct.Links.Length);
        Assert.Equal(leaf.Hash, decodedStruct.Links.Span[0]);
        Assert.Equal(codeBundle.Hash, decodedStruct.Links.Span[1]);
        Assert.Equal(0x1234u, decodedStruct.Header.SchemaOrCodecTag);

        var region = HermjollObject.CreateRegionImage([codeBundle.Hash], payload.AsSpan(0, 64), tileArchId: 2);
        var decodedRegion = HermjollObjectCodec.Decode(region.RawEnvelope.Span, region.Hash);
        Assert.Equal(ObjectKind.RegionImage, decodedRegion.Header.Kind);
        Assert.Equal(64, decodedRegion.Payload.Length);

        var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var signedRoot = HermjollObject.CreateSignedRoot(structNode.Hash, [], seqEpoch: 1, clockTicks: 42, signer, namespaceTag: 9);
        var decodedRoot = HermjollObjectCodec.Decode(signedRoot.RawEnvelope.Span, signedRoot.Hash);
        Assert.Equal(ObjectKind.SignedRoot, decodedRoot.Header.Kind);
        Assert.True(HermjollObjectCodec.VerifySignedRootSignature(decodedRoot));
    }

    [Theory]
    [InlineData(SigAlg.Ed25519, SigningKeyPair.Ed25519PublicKeyLength, SigningKeyPair.Ed25519SignatureLength)]
    [InlineData(SigAlg.MlDsa65, SigningKeyPair.MlDsa65PublicKeyLength, SigningKeyPair.MlDsa65SignatureLength)]
    [InlineData(SigAlg.HybridEd25519MlDsa65, SigningKeyPair.HybridPublicKeyLength, SigningKeyPair.HybridSignatureLength)]
    public void SignedRoot_PqAgileAlgorithms_SignVerifyAndDetectTamper(SigAlg alg, int expectedPubLen, int expectedSigLen)
    {
        var leaf = HermjollObject.CreateRawLeaf("pq-signed-root-target"u8);
        var signer = SigningKeyPair.Generate(alg);
        var root = HermjollObject.CreateSignedRoot(leaf.Hash, [], seqEpoch: 7, clockTicks: 999, signer, namespaceTag: 42);

        Assert.NotNull(root.SignedRoot);
        Assert.Equal(expectedPubLen, root.SignedRoot!.PublicKey.Length);
        Assert.Equal(expectedSigLen, root.SignedRoot.Signature.Length);
        Assert.Equal(signer.SignerIdHint, root.SignedRoot.Header.SignerIdHint);
        Assert.True(HermjollObjectCodec.VerifySignedRootSignature(root));

        // Flip 1 bit in signature -> Decode succeeds structurally (with new hash), VerifySignedRootSignature MUST fail!
        var tampered = root.RawEnvelope.ToArray();
        tampered[^1] ^= 0x01;
        var decodedTampered = HermjollObjectCodec.Decode(tampered);
        Assert.False(HermjollObjectCodec.VerifySignedRootSignature(decodedTampered));

        // For hybrid, flipping 1 bit in the Ed25519 half MUST also fail verification.
        if (alg == SigAlg.HybridEd25519MlDsa65)
        {
            var tamperedEd = root.RawEnvelope.ToArray();
            tamperedEd[tamperedEd.Length - expectedSigLen] ^= 0x80;
            Assert.False(HermjollObjectCodec.VerifySignedRootSignature(HermjollObjectCodec.Decode(tamperedEd)));
        }
    }

    [Fact]
    public void NegativeControls_EnvelopeBoundsReservedAndHashMismatch_Rejected()
    {
        // Oversize > 65536 B body
        var oversize = new byte[HermjollObjectCodec.MaxBodySize + 1];
        var exOversize = Assert.Throws<StoreException>(() => HermjollObject.CreateRawLeaf(oversize));
        Assert.Equal(StoreErrorCode.InvalidEnvelope, exOversize.ErrorCode);

        var valid = HermjollObject.CreateRawLeaf("hello-hermjoll"u8);

        // 1-bit flip -> HashMismatch when verified against claimed hash
        var bitFlipped = valid.RawEnvelope.ToArray();
        bitFlipped[^1] ^= 0x01;
        var exHash = Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(bitFlipped, valid.Hash));
        Assert.Equal(StoreErrorCode.HashMismatch, exHash.ErrorCode);

        // Non-zero reserved bytes -> InvalidEnvelope
        var badReserved = valid.RawEnvelope.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badReserved.AsSpan(28, 4), 1);
        var exRes = Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badReserved));
        Assert.Equal(StoreErrorCode.InvalidEnvelope, exRes.ErrorCode);

        // Bad magic, bad version, bad hash_alg, bad object_kind, reserved flags
        var badMagic = valid.RawEnvelope.ToArray();
        badMagic[0] = (byte)'X';
        Assert.Equal(StoreErrorCode.InvalidEnvelope, Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badMagic)).ErrorCode);

        var badVersion = valid.RawEnvelope.ToArray();
        badVersion[4] = 2;
        Assert.Equal(StoreErrorCode.InvalidEnvelope, Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badVersion)).ErrorCode);

        var badHashAlg = valid.RawEnvelope.ToArray();
        badHashAlg[5] = (byte)HashAlg.Blake3;
        Assert.Equal(StoreErrorCode.InvalidEnvelope, Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badHashAlg)).ErrorCode);

        var badKind = valid.RawEnvelope.ToArray();
        badKind[6] = 0x7F;
        Assert.Equal(StoreErrorCode.InvalidEnvelope, Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badKind)).ErrorCode);

        var badFlags = valid.RawEnvelope.ToArray();
        badFlags[7] = 0x80;
        Assert.Equal(StoreErrorCode.InvalidEnvelope, Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badFlags)).ErrorCode);

        // MerkleBranch logical_size mismatch & u64 overflow
        var leaf = HermjollObject.CreateRawLeaf("abcd"u8);
        var branch = HermjollObject.CreateMerkleBranch([new BranchEntry(leaf.Hash, 4)]);
        var badSum = branch.RawEnvelope.ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(badSum.AsSpan(16, 8), 999);
        Assert.Equal(StoreErrorCode.InvalidEnvelope, Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badSum)).ErrorCode);

        Assert.Equal(
            StoreErrorCode.InvalidEnvelope,
            Assert.Throws<StoreException>(() => HermjollObject.CreateMerkleBranch(
            [
                new BranchEntry(leaf.Hash, ulong.MaxValue - 10),
                new BranchEntry(leaf.Hash, 20),
            ])).ErrorCode);

        // SignedRoot sig_alg/length mismatch & wrong signer_id_hint
        var signer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var root = HermjollObject.CreateSignedRoot(leaf.Hash, [], 1, 1, signer);
        var badSrAlg = root.RawEnvelope.ToArray();
        var payloadStart = HermjollObjectCodec.HeaderSize + ContentHash.ByteLength;
        BinaryPrimitives.WriteUInt16LittleEndian(badSrAlg.AsSpan(payloadStart + 16, 2), (ushort)SigAlg.MlDsa65);
        Assert.Equal(StoreErrorCode.InvalidEnvelope, Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badSrAlg)).ErrorCode);

        var badSrHint = root.RawEnvelope.ToArray();
        badSrHint[payloadStart + 24] ^= 0xFF;
        Assert.Equal(StoreErrorCode.InvalidEnvelope, Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badSrHint)).ErrorCode);

        var badSrLen = root.RawEnvelope.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badSrLen.AsSpan(payloadStart + 20, 2), 16);
        Assert.Equal(StoreErrorCode.InvalidEnvelope, Assert.Throws<StoreException>(() => HermjollObjectCodec.Decode(badSrLen)).ErrorCode);
    }

    [Fact]
    public void MerkleHeightLimit_Exceeding32_ThrowsHeightLimitExceeded()
    {
        var store = new InMemoryContentStore();
        var current = HermjollObject.CreateRawLeaf("leaf"u8);
        store.Put(current);

        for (var i = 0; i < 33; i++)
        {
            current = HermjollObject.CreateMerkleBranch([new BranchEntry(current.Hash, current.Header.LogicalSize)]);
            store.Put(current);
        }

        var ex = Assert.Throws<StoreException>(() => HermjollObjectCodec.ValidateMerkleDag(current.Hash, store));
        Assert.Equal(StoreErrorCode.HeightLimitExceeded, ex.ErrorCode);

        var seekEx = Assert.Throws<StoreException>(() => ContentChunker.ReadRange(current.Hash, store, 0, 2));
        Assert.Equal(StoreErrorCode.HeightLimitExceeded, seekEx.ErrorCode);
    }

    [Fact]
    public void ContentChunker_Fixed4KiB_And_FastCdc_DeterministicAndRangeReadable()
    {
        var data = new byte[600_000];
        new Hermjoll.Network.CacheEngine.Transport.DeterministicNetworkRng(1337).Fill(data);

        // Fixed 4 KiB: 600 KB -> 147 leaves -> 2 branch levels (fan-out 128)
        var store1 = new InMemoryContentStore();
        var store2 = new InMemoryContentStore();
        var fixedRoot1 = ContentChunker.ChunkFixed(data, store1);
        var fixedRoot2 = ContentChunker.ChunkFixed(data, store2);
        Assert.Equal(fixedRoot1, fixedRoot2);
        Assert.Equal(2, HermjollObjectCodec.ValidateMerkleDag(fixedRoot1, store1));

        // O(log n) range reads spanning multiple leaves and boundaries
        var sliceFixed = ContentChunker.ReadRange(fixedRoot1, store1, offset: 4090, length: 9000);
        Assert.True(data.AsSpan(4090, 9000).SequenceEqual(sliceFixed));

        var tailFixed = ContentChunker.ReadRange(fixedRoot1, store1, offset: (ulong)(data.Length - 25), length: 100);
        Assert.Equal(25, tailFixed.Length);
        Assert.True(data.AsSpan(data.Length - 25, 25).SequenceEqual(tailFixed));

        // FastCDC: deterministic cut points within [4 KiB, 64 KiB]
        Assert.Equal(256, ContentChunker.NormativeGearTable.Length);
        var cdcLengths1 = ContentChunker.ComputeFastCdcChunkLengths(data);
        var cdcLengths2 = ContentChunker.ComputeFastCdcChunkLengths(data);
        Assert.Equal(cdcLengths1, cdcLengths2);
        Assert.Equal(data.Length, cdcLengths1.Sum());
        for (var i = 0; i < cdcLengths1.Count - 1; i++)
        {
            Assert.InRange(cdcLengths1[i], ContentChunker.FastCdcMinSize, ContentChunker.FastCdcMaxSize);
        }

        var cdcStore1 = new InMemoryContentStore();
        var cdcStore2 = new InMemoryContentStore();
        var cdcRoot1 = ContentChunker.ChunkFastCdc(data, cdcStore1);
        var cdcRoot2 = ContentChunker.ChunkFastCdc(data, cdcStore2);
        Assert.Equal(cdcRoot1, cdcRoot2);
        Assert.True(HermjollObjectCodec.ValidateMerkleDag(cdcRoot1, cdcStore1) <= 2);

        var sliceCdc = ContentChunker.ReadRange(cdcRoot1, cdcStore1, offset: 123_456, length: 45_678);
        Assert.True(data.AsSpan(123_456, 45_678).SequenceEqual(sliceCdc));

        // FastCDC dedup resilience: inserting 17 bytes at front preserves majority of downstream chunks!
        var shifted = new byte[17 + data.Length];
        data.CopyTo(shifted, 17);
        var cdcStoreShifted = new InMemoryContentStore();
        _ = ContentChunker.ChunkFastCdc(shifted, cdcStoreShifted);
        var sharedChunks = cdcStore1.EnumerateHashes().Intersect(cdcStoreShifted.EnumerateHashes()).Count();
        Assert.True(sharedChunks >= 10, $"Expected FastCDC to deduplicate downstream chunks after insertion, got {sharedChunks}.");
    }

    [Theory]
    [InlineData(CipherId.ChaCha20Poly1305)]
    [InlineData(CipherId.Aes256Gcm)]
    public void ObjectEncryption_RandomAndConvergent_VerifyAadAndNegativeControls(CipherId cipherId)
    {
        var inner = HermjollObject.CreateStructNode(
            [HermjollObject.CreateRawLeaf("child"u8).Hash],
            "secret-payload-bytes"u8,
            schemaTag: 77);

        // Random mode: two encryptions produce distinct ciphertext hashes and keys.
        var (enc1, cap1) = ObjectEncryption.Encrypt(inner, cipherId, KeyMode.Random);
        var (enc2, cap2) = ObjectEncryption.Encrypt(inner, cipherId, KeyMode.Random);
        Assert.True(enc1.IsEncrypted);
        Assert.Equal(0u, enc1.Header.LinkCount); // hides internal graph links!
        Assert.NotEqual(enc1.Hash, enc2.Hash);
        Assert.NotEqual(cap1, cap2);

        // 68-byte ReadCap round-trip
        Span<byte> capBytes = stackalloc byte[ReadCap.ByteLength];
        cap1.WriteTo(capBytes);
        var parsedCap = ReadCap.FromBytes(capBytes);
        Assert.Equal(cap1, parsedCap);

        // Decrypt round-trip
        var decrypted = ObjectEncryption.Decrypt(enc1, parsedCap);
        Assert.Equal(inner.Hash, decrypted.Hash);
        Assert.Equal(1, decrypted.Links.Length);

        // Convergent mode: identical salt -> identical ciphertext; different salt -> distinct ciphertext
        var (conv1, convCap1) = ObjectEncryption.Encrypt(inner, cipherId, KeyMode.Convergent, "tenant-alpha"u8);
        var (conv2, convCap2) = ObjectEncryption.Encrypt(inner, cipherId, KeyMode.Convergent, "tenant-alpha"u8);
        var (conv3, _) = ObjectEncryption.Encrypt(inner, cipherId, KeyMode.Convergent, "tenant-beta"u8);
        Assert.Equal(conv1.Hash, conv2.Hash);
        Assert.Equal(convCap1, convCap2);
        Assert.NotEqual(conv1.Hash, conv3.Hash);
        Assert.Equal(inner.Hash, ObjectEncryption.Decrypt(conv1, convCap1).Hash);

        // Wrong key -> DecryptionFailed
        var wrongKeyCap = cap1 with { Key0 = cap1.Key0 ^ 1UL };
        Assert.Equal(
            StoreErrorCode.DecryptionFailed,
            Assert.Throws<StoreException>(() => ObjectEncryption.Decrypt(enc1, wrongKeyCap)).ErrorCode);

        // Outer header AAD tamper (flip LogicalSize in outer 32-byte header, re-wrap with new hash) -> DecryptionFailed!
        var aadTampered = enc1.RawEnvelope.ToArray();
        aadTampered[16] ^= 0x01;
        var rewrapped = HermjollObjectCodec.Decode(aadTampered);
        var capWithNewHash = cap1 with { Hash = rewrapped.Hash };
        Assert.Equal(
            StoreErrorCode.DecryptionFailed,
            Assert.Throws<StoreException>(() => ObjectEncryption.Decrypt(rewrapped, capWithNewHash)).ErrorCode);

        // Ciphertext/tag tamper -> DecryptionFailed
        var tagTampered = enc1.RawEnvelope.ToArray();
        tagTampered[^1] ^= 0x01;
        var rewrappedTag = HermjollObjectCodec.Decode(tagTampered);
        Assert.Equal(
            StoreErrorCode.DecryptionFailed,
            Assert.Throws<StoreException>(() => ObjectEncryption.Decrypt(rewrappedTag, cap1 with { Hash = rewrappedTag.Hash })).ErrorCode);
    }

    [Fact]
    public void DiskContentStore_AtomicWritePersistenceAndCorruptionDetection()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hermjoll-disk-test-{Guid.NewGuid():N}");
        try
        {
            var leaf = HermjollObject.CreateRawLeaf("durable-disk-block"u8);
            var store = new DiskContentStore(tempDir);
            var hash = store.PutVerified(leaf.RawEnvelope.Span, leaf.Hash);
            Assert.Equal(leaf.Hash, hash);
            Assert.True(store.Contains(hash));
            Assert.Equal(1, store.Count);
            Assert.Equal(leaf.EnvelopeByteLength, store.TotalBytes);

            // Reopen fresh instance -> rebuilds index and verifies intact read.
            var reopened = new DiskContentStore(tempDir);
            Assert.True(reopened.TryGet(hash, out var loaded));
            Assert.Equal(leaf.Hash, loaded.Hash);

            // Corrupt 1 bit on disk -> read MUST fail with HashMismatch!
            var objPath = reopened.GetObjectPath(hash);
            var diskBytes = File.ReadAllBytes(objPath);
            diskBytes[^1] ^= 0x40;
            File.WriteAllBytes(objPath, diskBytes);

            var ex = Assert.Throws<StoreException>(() => reopened.GetRequired(hash));
            Assert.Equal(StoreErrorCode.HashMismatch, ex.ErrorCode);

            Assert.True(reopened.Remove(hash));
            Assert.False(reopened.Contains(hash));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
