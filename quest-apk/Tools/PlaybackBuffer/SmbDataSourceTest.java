package com.abplayer.xr;

import android.net.Uri;
import androidx.media3.common.C;
import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DataSourceException;
import androidx.media3.datasource.DataSpec;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;
import java.util.concurrent.atomic.AtomicReference;
import javax.crypto.Cipher;
import javax.crypto.Mac;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/**
 * Offline loopback SMB2/SMB3 server and Media3 SmbDataSource verification suite.
 * Covers independent crypto vectors (MD4, AES-128-CMAC, SP800-108 KDF),
 * SMB 2.1 HMAC-SHA256 & SMB 3.1.1 CMAC/AES-GCM (session & tree encryption),
 * mandatory response signing/encryption negative tests, Guest vs password-downgrade rejection,
 * strict 1-credit ledger enforcement, NDR/packet bounds overflow safety,
 * true 64-bit SplitMix64 >4 GiB & 4 GiB boundary-crossing Range/Seek verification,
 * stale-lease abort isolation, async cancel during handshake, credential revocation,
 * multi-attempt reconnect & file-change detection, and single-frame slow-drip VodLoadControl telemetry.
 */
public final class SmbDataSourceTest {
    private static final long FOUR_GIB = 4L * 1024L * 1024L * 1024L;
    private static final long LARGE_VIRTUAL_FILE_SIZE = 5L * 1024L * 1024L * 1024L + 12345L; // >5 GiB

    /** True 64-bit SplitMix64 byte generator whose output strictly depends on BOTH high and low 32 bits of offset. */
    static byte expectedByteAt(long offset) {
        long z = offset + 0x9E3779B97F4A7C15L;
        z = (z ^ (z >>> 30)) * 0xBF58476D1CE4E5B9L;
        z = (z ^ (z >>> 27)) * 0x94D049BB133111EBL;
        return (byte) ((z ^ (z >>> 31)) & 0xFFL);
    }

    private static String toHex(byte[] bytes) {
        StringBuilder sb = new StringBuilder(bytes.length * 2);
        for (byte b : bytes) sb.append(String.format(Locale.ROOT, "%02x", b & 0xFF));
        return sb.toString();
    }

    private static byte[] fromHex(String hex) {
        int len = hex.length() / 2;
        byte[] out = new byte[len];
        for (int i = 0; i < len; i++) {
            out[i] = (byte) Integer.parseInt(hex.substring(i * 2, i * 2 + 2), 16);
        }
        return out;
    }

    private static void testCryptoVectors() throws Exception {
        // RFC 1320 MD4 official test vectors
        assert "31d6cfe0d16ae931b73c59d7e0c089c0".equals(toHex(SmbProtocol.md4(new byte[0])));
        assert "bde52cb31de33e46245e05fbdbd6fb24".equals(toHex(SmbProtocol.md4("a".getBytes(StandardCharsets.US_ASCII))));
        assert "a448017aaf21d8525fc10ae87aa6729d".equals(toHex(SmbProtocol.md4("abc".getBytes(StandardCharsets.US_ASCII))));
        assert "d9130a8164549fe818874806e1c7014b".equals(toHex(SmbProtocol.md4("message digest".getBytes(StandardCharsets.US_ASCII))));

        // RFC 4493 AES-128-CMAC official test vectors
        byte[] key = fromHex("2b7e151628aed2a6abf7158809cf4f3c");
        assert "bb1d6929e95937287fa37d129b756746".equals(toHex(SmbProtocol.aes128Cmac(key, new byte[0])));
        byte[] msg16 = fromHex("6bc1bee22e409f96e93d7e117393172a");
        assert "070a16b46b4d4144f79bdd9dd04a287c".equals(toHex(SmbProtocol.aes128Cmac(key, msg16)));
        byte[] msg40 = fromHex("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411");
        assert "dfa66747de9ae63030ca32611497c827".equals(toHex(SmbProtocol.aes128Cmac(key, msg40)));

        // Independent SP800-108 KDF vector verified externally via Python HMAC-SHA256
        byte[] kdf = SmbProtocol.sp800108Kdf(key, "SMBSigningKey\0".getBytes(StandardCharsets.US_ASCII), new byte[64], 128);
        assert "a190a1ab2dec9bd50770eee11079ab5a".equals(toHex(kdf)) : "Unexpected SP800-108 KDF: " + toHex(kdf);

        // Verify expectedByteAt genuinely distinguishes offsets separated by 2^32
        int diffs = 0;
        for (long i = 0; i < 1024; i++) {
            if (expectedByteAt(4_500_000_000L + i) != expectedByteAt((4_500_000_000L + i) & 0xFFFFFFFFL)) {
                diffs++;
            }
        }
        assert diffs > 900 : "64-bit byte pattern failed to distinguish >4GiB offsets";
    }

    private static void testUriParsingAndBoundsSafety() throws Exception {
        SmbDataSource.ParsedUri ok = SmbDataSource.parseSmbUriString("smb://192.0.2.76:445/Video%20Share/Sub/Movie%2B1.mkv");
        assert "192.0.2.76".equals(ok.host);
        assert ok.port == 445;
        assert "Video Share".equals(ok.share);
        assert "Sub/Movie+1.mkv".equals(ok.relativePath);

        // Literal '%' in valid filenames (P2-05)
        SmbDataSource.ParsedUri pct = SmbDataSource.parseSmbUriString("smb://192.0.2.76/video/100%25.mp4");
        assert "100%.mp4".equals(pct.relativePath);

        assert SmbDataSource.appliesVodLoadControl("smb://192.0.2.76/video/a.mkv", false, true);
        assert !SmbDataSource.appliesVodLoadControl("smb://192.0.2.76/video/a.mkv", true, true);
        assert !SmbDataSource.appliesVodLoadControl("smb://192.0.2.76/video/a.mkv", false, false);
        assert !SmbDataSource.appliesVodLoadControl("https://example.com/a.mp4", false, true);

        String[] badUris = new String[] {
            "smb://alice:secret@192.0.2.76/video/a.mp4",
            "smb://192.0.2.76/video/../secret.mp4",
            "smb://192.0.2.76/video/%2e%2e/secret.mp4",
            "smb://192.0.2.76/video/%252e%252e/secret.mp4",
            "smb://192.0.2.76/video/%252fsecret.mp4",
            "smb://192.0.2.76/video/file.mp4:ads",
            "smb://192.0.2.76/video/a.mp4?k=v",
            "smb://192.0.2.76/video/a.mp4#frag",
            "http://192.0.2.76/video/a.mp4"
        };
        for (String bad : badUris) {
            boolean rejected = false;
            try { SmbDataSource.parseSmbUriString(bad); } catch (IOException expected) { rejected = true; }
            assert rejected : "Should have rejected URI: " + bad;
        }

        // P1-04 / P1-05: NDR / RPC overflow & error status rejection without RuntimeException
        assert !SmbProtocol.validRange(100, 90, Integer.MAX_VALUE);
        assert !SmbProtocol.validRange(100, -1, 10);

        boolean truncatedRpcRejected = false;
        try {
            byte[] badPdu = new byte[24];
            badPdu[2] = 2; badPdu[3] = 0x03;
            SmbProtocol.putU16(badPdu, 8, 200); // fragLen > pdu.length
            SmbProtocol.appendRpcResponseStub(badPdu, new ByteArrayOutputStream());
        } catch (SmbProtocol.SmbException ex) {
            truncatedRpcRejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL;
        }
        assert truncatedRpcRejected : "Truncated RPC fragment must throw SmbException(PROTOCOL)";

        boolean overflowNdrRejected = false;
        try {
            ByteArrayOutputStream stub = new ByteArrayOutputStream();
            SmbProtocol.writeU32(stub, 1); SmbProtocol.writeU32(stub, 1);
            SmbProtocol.writeU32(stub, 0x20000); SmbProtocol.writeU32(stub, 500); // claims 500 entries in 28B buffer
            SmbProtocol.writeU32(stub, 0x20004); SmbProtocol.writeU32(stub, 500);
            SmbProtocol.parseNetShareEnumLevel1Stub(stub.toByteArray());
        } catch (SmbProtocol.SmbException ex) {
            overflowNdrRejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL;
        }
        assert overflowNdrRejected : "Overflowing NDR array must throw SmbException(PROTOCOL)";

        boolean win32AccessDeniedRejected = false;
        try {
            ByteArrayOutputStream stub = new ByteArrayOutputStream();
            SmbProtocol.writeU32(stub, 1); SmbProtocol.writeU32(stub, 1);
            SmbProtocol.writeU32(stub, 0); // null container
            SmbProtocol.writeU32(stub, 0); // TotalEntries
            SmbProtocol.writeU32(stub, 0); // ResumeHandle ptr NULL
            SmbProtocol.writeU32(stub, 5); // Win32 ERROR_ACCESS_DENIED
            SmbProtocol.parseNetShareEnumLevel1Stub(stub.toByteArray());
        } catch (SmbProtocol.SmbException ex) {
            win32AccessDeniedRejected = ex.kind == SmbProtocol.ErrorKind.ACCESS_DENIED;
        }
        assert win32AccessDeniedRejected : "Win32 ERROR_ACCESS_DENIED in srvsvc must throw ACCESS_DENIED";

        boolean missingTrailerRejected = false;
        try {
            ByteArrayOutputStream stub = new ByteArrayOutputStream();
            SmbProtocol.writeU32(stub, 1); SmbProtocol.writeU32(stub, 1);
            SmbProtocol.writeU32(stub, 0); // null container
            SmbProtocol.writeU32(stub, 0); // TotalEntries
            SmbProtocol.writeU32(stub, 0); // ResumeHandle ptr NULL, missing trailing Win32 status
            SmbProtocol.parseNetShareEnumLevel1Stub(stub.toByteArray());
        } catch (SmbProtocol.SmbException ex) {
            missingTrailerRejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL;
        }
        assert missingTrailerRejected : "srvsvc stub missing trailing Win32 status must throw PROTOCOL";

        // P2-A: 28-byte BindAck without context result list must be rejected
        boolean shortBindAckRejected = false;
        try {
            byte[] shortBind = new byte[28];
            shortBind[0] = 5; shortBind[2] = 12;
            SmbProtocol.putU16(shortBind, 8, 28);
            SmbProtocol.putU32(shortBind, 12, 1);
            SmbProtocol.validateSrvsvcBindAck(shortBind, 1);
        } catch (SmbProtocol.SmbException ex) {
            shortBindAckRejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL;
        }
        assert shortBindAckRejected : "P2-A: BindAck missing result list must throw PROTOCOL";

        // P2-B: RPC response with mismatched callId must be rejected
        boolean badCallIdRejected = false;
        try {
            byte[] pdu = new byte[28];
            pdu[0] = 5; pdu[2] = 2; pdu[3] = 0x03;
            SmbProtocol.putU16(pdu, 8, 28);
            SmbProtocol.putU32(pdu, 12, 99); // wrong callId
            SmbProtocol.appendRpcResponseStub(pdu, 3, new ByteArrayOutputStream());
        } catch (SmbProtocol.SmbException ex) {
            badCallIdRejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL;
        }
        assert badCallIdRejected : "P2-B: RPC response with mismatched callId must throw PROTOCOL";

        // P2-C: Corrupted FileDirectoryInformation (short entry / bad NextEntryOffset) must throw PROTOCOL
        boolean badDirShortRejected = false;
        try {
            SmbProtocol.parseFileDirectoryInfo(new byte[32], 0, 32, new ArrayList<>(), 100);
        } catch (SmbProtocol.SmbException ex) {
            badDirShortRejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL;
        }
        assert badDirShortRejected : "P2-C: truncated FileDirectoryInformation must throw PROTOCOL";

        boolean badDirNextOffRejected = false;
        try {
            byte[] badDir = new byte[128];
            SmbProtocol.putU32(badDir, 0, 64); // NextEntryOffset overlaps filename (64 + 8 = 72)
            SmbProtocol.putU32(badDir, 60, 8); // 4 UTF-16LE chars
            SmbProtocol.parseFileDirectoryInfo(badDir, 0, badDir.length, new ArrayList<>(), 100);
        } catch (SmbProtocol.SmbException ex) {
            badDirNextOffRejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL;
        }
        assert badDirNextOffRejected : "P2-C: overlapping NextEntryOffset must throw PROTOCOL";
    }

    private static void testProtectionEnforcementDialectsGuestAndCredits() throws Exception {
        // 1) SMB 3.1.1 + session-level encryption (covers TREE_CONNECT too!) + signed final SESSION_SETUP + paginated srvsvc
        MockConfig cfgEnc = new MockConfig("alice", "NasPass!2026");
        cfgEnc.requireSigning = true;
        cfgEnc.encryptSession = true;
        cfgEnc.paginatedShareEnum = true;
        try (MockSmbServer server = new MockSmbServer(cfgEnc)) {
            try (SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
                sess.negotiate();
                assert sess.getDialect() == SmbProtocol.DIALECT_311;
                sess.authenticate("WORKGROUP", "alice", "NasPass!2026", false);
                assert sess.isEncryptSession();

                List<SmbProtocol.ShareInfo> shares = sess.listShares();
                int diskShares = 0;
                for (SmbProtocol.ShareInfo s : shares) if (s.isDiskShare()) diskShares++;
                assert diskShares == 2;

                SmbProtocol.TreeHandle tree = sess.treeConnect("video");
                assert tree.encryptData;
                SmbProtocol.DirectoryListResult dirRes = sess.listDirectoryResult(tree, "", 2);
                assert dirRes.entries.size() == 2 && dirRes.truncated : "Directory cap must report truncated=true";
                SmbProtocol.FileHandle fh = sess.openFileReadOnly(tree, "demo_4k.mkv");
                byte[] buf = new byte[4096];
                int n = sess.readFile(tree, fh, 128L, buf, 0, buf.length);
                assert n == 4096;
                for (int i = 0; i < n; i++) assert buf[i] == expectedByteAt(128L + i);
                sess.closeFile(tree, fh);
                sess.treeDisconnect(tree);
                sess.logoffQuietly();
            }
            assert server.encryptedTreeConnects.get() >= 2 : "Session-level encryption must encrypt TREE_CONNECT";

            // Probe extracts NetBIOS & DNS hostname
            try (SmbProtocol.Session probe = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
                SmbProtocol.ProbeInfo info = probe.probeNegotiateAndChallenge();
                assert "NAS1".equals(info.netbiosName) && "nas1.local".equals(info.dnsName);
            }
        }

        // 2) P0-01 Negative tests: unsigned final SESSION_SETUP, unsigned READ, forged CMAC, plaintext to encrypted
        MockConfig cfgUnsignedSess = new MockConfig("alice", "NasPass!2026");
        cfgUnsignedSess.requireSigning = true;
        cfgUnsignedSess.omitSessionSetupSignature = true;
        try (MockSmbServer server = new MockSmbServer(cfgUnsignedSess);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            sess.negotiate();
            boolean rejected = false;
            try { sess.authenticate("", "alice", "NasPass!2026", false); }
            catch (SmbProtocol.SmbException ex) { rejected = ex.kind == SmbProtocol.ErrorKind.AUTH; }
            assert rejected : "P0-01: unsigned final SESSION_SETUP when signing required must fail";
        }

        MockConfig cfgUnsignedRead = new MockConfig("alice", "NasPass!2026");
        cfgUnsignedRead.requireSigning = true;
        cfgUnsignedRead.omitReadSignature = true;
        try (MockSmbServer server = new MockSmbServer(cfgUnsignedRead);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            sess.negotiate();
            sess.authenticate("", "alice", "NasPass!2026", false);
            SmbProtocol.TreeHandle tree = sess.treeConnect("video");
            SmbProtocol.FileHandle fh = sess.openFileReadOnly(tree, "demo_4k.mkv");
            boolean rejected = false;
            try { sess.readFile(tree, fh, 0L, new byte[64], 0, 64); }
            catch (SmbProtocol.SmbException ex) { rejected = ex.kind == SmbProtocol.ErrorKind.AUTH; }
            assert rejected : "P0-01: unsigned READ response when signing required must fail";
        }

        MockConfig cfgBadSig = new MockConfig("alice", "NasPass!2026");
        cfgBadSig.requireSigning = true;
        cfgBadSig.corruptReadSignature = true;
        try (MockSmbServer server = new MockSmbServer(cfgBadSig);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            sess.negotiate();
            sess.authenticate("", "alice", "NasPass!2026", false);
            SmbProtocol.TreeHandle tree = sess.treeConnect("video");
            SmbProtocol.FileHandle fh = sess.openFileReadOnly(tree, "demo_4k.mkv");
            boolean rejected = false;
            try { sess.readFile(tree, fh, 0L, new byte[64], 0, 64); }
            catch (SmbProtocol.SmbException ex) { rejected = ex.kind == SmbProtocol.ErrorKind.AUTH; }
            assert rejected : "P0-01: corrupted signature must fail";
        }

        MockConfig cfgPlaintextOnEnc = new MockConfig("alice", "NasPass!2026");
        cfgPlaintextOnEnc.requireSigning = true;
        cfgPlaintextOnEnc.encryptTree = true;
        cfgPlaintextOnEnc.downgradeReadToPlaintext = true;
        try (MockSmbServer server = new MockSmbServer(cfgPlaintextOnEnc);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            sess.negotiate();
            sess.authenticate("", "alice", "NasPass!2026", false);
            SmbProtocol.TreeHandle tree = sess.treeConnect("video");
            SmbProtocol.FileHandle fh = sess.openFileReadOnly(tree, "demo_4k.mkv");
            boolean rejected = false;
            try { sess.readFile(tree, fh, 0L, new byte[64], 0, 64); }
            catch (SmbProtocol.SmbException ex) { rejected = ex.kind == SmbProtocol.ErrorKind.AUTH; }
            assert rejected : "P0-01: plaintext response on encrypted tree must fail";
        }

        // 3) P1-02 + Dialect Matrix: SMB 2.0.2, 2.1, 3.0, 3.0.2 signed reads + wrong password non-leak
        int[] legacyAnd30Dialects = new int[] {
            SmbProtocol.DIALECT_202,
            SmbProtocol.DIALECT_210,
            SmbProtocol.DIALECT_300,
            SmbProtocol.DIALECT_302
        };
        for (int d : legacyAnd30Dialects) {
            MockConfig cfgD = new MockConfig("alice", "NasPass!2026");
            cfgD.dialect = d;
            cfgD.requireSigning = true;
            try (MockSmbServer server = new MockSmbServer(cfgD);
                 SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
                sess.negotiate();
                assert sess.getDialect() == d : "Expected dialect 0x" + Integer.toHexString(d);
                sess.authenticate("", "alice", "NasPass!2026", false);
                SmbProtocol.TreeHandle tree = sess.treeConnect("video");
                SmbProtocol.FileHandle fh = sess.openFileReadOnly(tree, "demo_4k.mkv");
                byte[] buf = new byte[1024];
                assert sess.readFile(tree, fh, 0L, buf, 0, buf.length) == 1024;
                for (int i = 0; i < buf.length; i++) assert buf[i] == expectedByteAt(i);
                sess.closeFile(tree, fh);
            }
        }

        // Restored security assertion: wrong password returns non-retryable AUTH & never leaks secret in message
        MockConfig cfgBadPass = new MockConfig("alice", "NasPass!2026");
        try (MockSmbServer server = new MockSmbServer(cfgBadPass);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            sess.negotiate();
            String wrongSecret = "SuperSecretWrongPass#99";
            boolean badPassBlocked = false;
            try {
                sess.authenticate("", "alice", wrongSecret, false);
            } catch (SmbProtocol.SmbException ex) {
                badPassBlocked = ex.kind == SmbProtocol.ErrorKind.AUTH
                        && !ex.isRetryable()
                        && (ex.getMessage() == null || !ex.getMessage().contains(wrongSecret));
            }
            assert badPassBlocked : "Wrong password must throw non-retryable AUTH without leaking secret";
        }

        // P1-A: Async STATUS_PENDING -> async STATUS_SUCCESS (high32 of AsyncId == 0 while TreeId != 0),
        //       async STATUS_PENDING -> async error, and mismatched AsyncId rejection!
        MockConfig cfgAsyncOk = new MockConfig("alice", "NasPass!2026");
        cfgAsyncOk.requireSigning = true;
        cfgAsyncOk.asyncReadMode = 1; // pending -> async success with asyncId=0x00000000_00000042L
        try (MockSmbServer server = new MockSmbServer(cfgAsyncOk);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            sess.negotiate();
            sess.authenticate("", "alice", "NasPass!2026", false);
            SmbProtocol.TreeHandle tree = sess.treeConnect("video");
            SmbProtocol.FileHandle fh = sess.openFileReadOnly(tree, "demo_4k.mkv");
            byte[] buf = new byte[1024];
            assert sess.readFile(tree, fh, 512L, buf, 0, buf.length) == 1024 : "P1-A: async completion must succeed";
            for (int i = 0; i < buf.length; i++) assert buf[i] == expectedByteAt(512L + i);
            sess.closeFile(tree, fh);
        }

        MockConfig cfgAsyncErr = new MockConfig("alice", "NasPass!2026");
        cfgAsyncErr.requireSigning = true;
        cfgAsyncErr.asyncReadMode = 2; // pending -> async STATUS_ACCESS_DENIED
        try (MockSmbServer server = new MockSmbServer(cfgAsyncErr);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            sess.negotiate();
            sess.authenticate("", "alice", "NasPass!2026", false);
            SmbProtocol.TreeHandle tree = sess.treeConnect("video");
            SmbProtocol.FileHandle fh = sess.openFileReadOnly(tree, "demo_4k.mkv");
            boolean asyncErrCaught = false;
            try { sess.readFile(tree, fh, 0L, new byte[1024], 0, 1024); }
            catch (SmbProtocol.SmbException ex) { asyncErrCaught = ex.kind == SmbProtocol.ErrorKind.ACCESS_DENIED; }
            assert asyncErrCaught : "P1-A: async error completion must propagate ACCESS_DENIED";
        }

        MockConfig cfgAsyncBadId = new MockConfig("alice", "NasPass!2026");
        cfgAsyncBadId.requireSigning = true;
        cfgAsyncBadId.asyncReadMode = 3; // pending asyncId=0x42 -> final asyncId=0x99
        try (MockSmbServer server = new MockSmbServer(cfgAsyncBadId);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            sess.negotiate();
            sess.authenticate("", "alice", "NasPass!2026", false);
            SmbProtocol.TreeHandle tree = sess.treeConnect("video");
            SmbProtocol.FileHandle fh = sess.openFileReadOnly(tree, "demo_4k.mkv");
            boolean asyncMismatchRejected = false;
            try { sess.readFile(tree, fh, 0L, new byte[1024], 0, 1024); }
            catch (SmbProtocol.SmbException ex) { asyncMismatchRejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL; }
            assert asyncMismatchRejected : "P1-A: mismatched AsyncId must throw PROTOCOL";
        }

        // P1-D: READ DataOffset=64 overlapping fixed response body must be rejected!
        MockConfig cfgBadReadOff = new MockConfig("alice", "NasPass!2026");
        cfgBadReadOff.corruptReadDataOffset64 = true;
        try (MockSmbServer server = new MockSmbServer(cfgBadReadOff);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            sess.negotiate();
            sess.authenticate("", "alice", "NasPass!2026", false);
            SmbProtocol.TreeHandle tree = sess.treeConnect("video");
            SmbProtocol.FileHandle fh = sess.openFileReadOnly(tree, "demo_4k.mkv");
            boolean overlapRejected = false;
            try { sess.readFile(tree, fh, 0L, new byte[64], 0, 64); }
            catch (SmbProtocol.SmbException ex) { overlapRejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL; }
            assert overlapRejected : "P1-D: READ DataOffset=64 overlapping fixed response body must throw PROTOCOL";
        }

        // P2-E: Truncated SMB 3.1.1 Preauth context (claims saltLen=32 inside 6-byte context) must be rejected!
        MockConfig cfgBadSalt = new MockConfig("alice", "NasPass!2026");
        cfgBadSalt.corruptPreauthSaltLen = true;
        try (MockSmbServer server = new MockSmbServer(cfgBadSalt);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            boolean saltRejected = false;
            try { sess.negotiate(); }
            catch (SmbProtocol.SmbException ex) { saltRejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL; }
            assert saltRejected : "P2-E: truncated Preauth salt length must throw PROTOCOL";
        }

        MockConfig cfgGuest = new MockConfig("alice", "NasPass!2026");
        cfgGuest.allowGuest = true;
        cfgGuest.mapUnknownToGuest = true;
        try (MockSmbServer server = new MockSmbServer(cfgGuest)) {
            // Explicit Guest succeeds
            try (SmbProtocol.Session guestSess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
                guestSess.negotiate();
                guestSess.authenticate("", "", "", true);
                SmbProtocol.TreeHandle tree = guestSess.treeConnect("video");
                SmbProtocol.FileHandle fh = guestSess.openFileReadOnly(tree, "demo_4k.mkv");
                assert guestSess.readFile(tree, fh, 0L, new byte[128], 0, 128) == 128;
            }
            // Password login silently mapped to Guest by server MUST be rejected!
            try (SmbProtocol.Session downgradeSess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
                downgradeSess.negotiate();
                boolean rejected = false;
                try { downgradeSess.authenticate("", "alice", "wrong-pass", false); }
                catch (SmbProtocol.SmbException ex) { rejected = ex.kind == SmbProtocol.ErrorKind.AUTH; }
                assert rejected : "P1-02: unintended password->Guest downgrade must fail";
            }
        }

        MockConfig cfgNoPreauth = new MockConfig("alice", "NasPass!2026");
        cfgNoPreauth.omitPreauthContext = true;
        try (MockSmbServer server = new MockSmbServer(cfgNoPreauth);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            boolean rejected = false;
            try { sess.negotiate(); }
            catch (SmbProtocol.SmbException ex) { rejected = ex.kind == SmbProtocol.ErrorKind.PROTOCOL; }
            assert rejected : "P1-02: SMB 3.1.1 without SHA-512 preauth context must fail";
        }

        // 4) P1-03: Strict 1-credit server rejects any over-charged request -> credit ledger stays exact at 1!
        MockConfig cfgLowCredit = new MockConfig("alice", "NasPass!2026");
        cfgLowCredit.requireSigning = true;
        cfgLowCredit.creditsPerGrant = 1;
        cfgLowCredit.enforceCreditLimit = true;
        try (MockSmbServer server = new MockSmbServer(cfgLowCredit);
             SmbProtocol.Session sess = new SmbProtocol.Session("127.0.0.1", server.port, 3000, 5000)) {
            sess.negotiate();
            assert sess.getCredits() == 1 : "After NEGOTIATE with 1 grant, credits must be 1, got " + sess.getCredits();
            sess.authenticate("", "alice", "NasPass!2026", false);
            assert sess.getCredits() == 1 : "After SESSION_SETUP with 1 grant, credits must be 1, got " + sess.getCredits();
            SmbProtocol.TreeHandle tree = sess.treeConnect("video");
            SmbProtocol.FileHandle fh = sess.openFileReadOnly(tree, "demo_4k.mkv");
            byte[] largeBuf = new byte[256 * 1024];
            // Must clamp to 64 KiB (1 credit) instead of requesting 256 KiB (4 credits)
            int n = sess.readFile(tree, fh, 0L, largeBuf, 0, largeBuf.length);
            assert n == 65536 : "Low-credit server should receive 64 KiB read, got " + n;
            assert server.creditViolations.get() == 0 : "Client violated server credit budget!";
        }
    }

    private static void testDataSourceSeekRangeReconnectPoolSecurityAndSlowDripTelemetry() throws Exception {
        MockConfig cfg = new MockConfig("alice", "NasPass!2026");
        cfg.requireSigning = true;
        try (MockSmbServer server = new MockSmbServer(cfg)) {
            SmbConnectionPool pool = new SmbConnectionPool();
            pool.registerServer("srv-nas1", "127.0.0.1", server.port, "password", "WORKGROUP", "alice", "NasPass!2026");

            // P1-06: Empty serverId MUST NOT fall back to host:port lookup!
            assert pool.resolveServerForUri("", "127.0.0.1", server.port) == null : "Empty serverId must never resolve credentials";
            // Restored security assertion: valid serverId with mismatched host MUST be rejected at both pool & DataSource.open levels!
            assert pool.resolveServerForUri("srv-nas1", "127.0.0.2", server.port) == null : "Mismatched host for serverId must be rejected";
            assert pool.resolveServerForUri("srv-nas1", "127.0.0.1", server.port) != null;

            SmbDataSource.SlotTracker tracker = new SmbDataSource.SlotTracker();
            tracker.cancelAll(); // Mimics PlayerAPI.buildSlotMediaSource calling cancelSlotCalls before factory creation

            Map<String, String> headers = Collections.singletonMap(SmbDataSource.HEADER_SERVER_ID, "srv-nas1");
            DataSource.Factory factory = new SmbDataSource.Factory(pool, tracker, "srv-nas1", 3000, 5000, 15);
            boolean wrongHostOpenBlocked = false;
            try {
                DataSource wrongHostDs = factory.createDataSource();
                wrongHostDs.open(new DataSpec.Builder()
                        .setUri(Uri.parse("smb://127.0.0.2:" + server.port + "/video/demo_4k.mkv"))
                        .setHttpRequestHeaders(headers).build());
            } catch (DataSourceException ex) {
                wrongHostOpenBlocked = ex.reason == PlaybackException.ERROR_CODE_IO_NO_PERMISSION;
            }
            assert wrongHostOpenBlocked : "DataSource.open must reject valid serverId with mismatched host";
            DataSource ds = factory.createDataSource();
            Uri mediaUri = Uri.parse("smb://127.0.0.1:" + server.port + "/video/demo_4k.mkv");

            // 1) True 64-bit >4 GiB Range read + continuous read crossing 4 GiB boundary!
            long highOffset = 4_500_000_000L;
            int rangeLen = 65_536;
            DataSpec rangeSpec = new DataSpec.Builder()
                    .setUri(mediaUri).setPosition(highOffset).setLength(rangeLen).setHttpRequestHeaders(headers).build();
            assert ds.open(rangeSpec) == rangeLen;
            byte[] rangeBuf = new byte[rangeLen];
            assert readFully(ds, rangeBuf) == rangeLen;
            for (int i = 0; i < rangeLen; i++) assert rangeBuf[i] == expectedByteAt(highOffset + i);
            ds.close();
            assert server.observedReadOffsets.contains(highOffset) : "Server never observed exact 64-bit offset " + highOffset;

            // Cross exact 4 GiB (0xFFFFFFFF -> 0x100000000) boundary
            long crossStart = FOUR_GIB - 4096L;
            int crossLen = 8192;
            assert ds.open(new DataSpec.Builder()
                    .setUri(mediaUri).setPosition(crossStart).setLength(crossLen).setHttpRequestHeaders(headers).build()) == crossLen;
            byte[] crossBuf = new byte[crossLen];
            assert readFully(ds, crossBuf) == crossLen;
            for (int i = 0; i < crossLen; i++) assert crossBuf[i] == expectedByteAt(crossStart + i);
            ds.close();
            assert server.observedReadOffsets.contains(crossStart);
            assert server.acceptedConnections.get() == 1 : "Warm pooled session must be reused across seeks";

            // 2) P1-08: Stale Lease.abortNow() after releaseHealthy() MUST NOT kill reused session!
            SmbConnectionPool.ServerConfig registered = pool.getRegisteredServer("srv-nas1");
            SmbConnectionPool.Lease l1 = pool.acquire(registered, "video", 3000, 5000);
            l1.releaseHealthy();
            SmbConnectionPool.Lease l2 = pool.acquire(registered, "video", 3000, 5000);
            assert l2.session == l1.session : "Expected pool reuse";
            l1.abortNow(); // Stale callback from old directory/thumbnail task!
            assert !l2.session.isClosed() : "P1-08: stale abortNow closed reused playback session!";
            SmbProtocol.FileHandle checkFh = l2.session.openFileReadOnly(l2.tree, "demo_4k.mkv");
            assert l2.session.readFile(l2.tree, checkFh, 0L, new byte[64], 0, 64) == 64;
            l2.session.closeFile(l2.tree, checkFh);
            l2.releaseHealthy();

            // 3) P1-06: Mismatched DataSpec serverId header or empty factory serverId rejected
            boolean badHeaderBlocked = false;
            try {
                ds.open(new DataSpec.Builder()
                        .setUri(mediaUri)
                        .setHttpRequestHeaders(Collections.singletonMap(SmbDataSource.HEADER_SERVER_ID, "other-srv"))
                        .build());
            } catch (DataSourceException ex) {
                badHeaderBlocked = ex.reason == PlaybackException.ERROR_CODE_IO_NO_PERMISSION;
            }
            assert badHeaderBlocked : "Mismatched DataSpec serverId header must fail";

            boolean emptyFactorySidBlocked = false;
            try {
                DataSource noSidDs = new SmbDataSource.Factory(pool, tracker, "", 3000, 5000, 15).createDataSource();
                noSidDs.open(new DataSpec.Builder().setUri(mediaUri).build());
            } catch (DataSourceException ex) {
                emptyFactorySidBlocked = ex.reason == PlaybackException.ERROR_CODE_IO_NO_PERMISSION;
            }
            assert emptyFactorySidBlocked : "Empty factory serverId must fail";

            // 4) Out-of-range (416) returns ERROR_CODE_IO_READ_POSITION_OUT_OF_RANGE and keeps pool healthy
            boolean gotOob = false;
            try {
                ds.open(new DataSpec.Builder().setUri(mediaUri).setPosition(LARGE_VIRTUAL_FILE_SIZE + 10L)
                        .setHttpRequestHeaders(headers).build());
            } catch (DataSourceException ex) {
                gotOob = ex.reason == PlaybackException.ERROR_CODE_IO_READ_POSITION_OUT_OF_RANGE;
            }
            assert gotOob && pool.getIdleCount() == 1;

            // 5) P1-11: Mid-stream drop + 1st reconnect fails + 2nd reconnect succeeds seamlessly!
            server.dropCountdown.set(2);
            server.failNextConnects.set(1); // First reconnect attempt fails, exercising attempt #2 inside retry loop!
            long recStart = 2_000_000L;
            int recTotal = SmbDataSource.READ_AHEAD_BYTES * 2 + 17_000;
            assert ds.open(new DataSpec.Builder()
                    .setUri(mediaUri).setPosition(recStart).setLength(recTotal).setHttpRequestHeaders(headers).build()) == recTotal;
            byte[] recBuf = new byte[recTotal];
            int recRead = 0;
            while (recRead < recTotal) {
                int n = ds.read(recBuf, recRead, Math.min(64 * 1024, recTotal - recRead));
                if (n == C.RESULT_END_OF_INPUT) break;
                recRead += n;
            }
            assert recRead == recTotal;
            for (int i = 0; i < recRead; i++) assert recBuf[i] == expectedByteAt(recStart + i);
            ds.close();
            assert server.forcedDrops.get() == 1 && server.rejectedConnects.get() == 1;

            // 6) P1-11: Remote file replaced/changed mid-stream -> reconnect rejects splicing!
            server.dropCountdown.set(2);
            assert ds.open(new DataSpec.Builder()
                    .setUri(mediaUri).setPosition(0L).setLength(SmbDataSource.READ_AHEAD_BYTES * 2)
                    .setHttpRequestHeaders(headers).build()) == SmbDataSource.READ_AHEAD_BYTES * 2;
            server.bumpFileVersionOnNextOpen.set(true);
            boolean changeDetected = false;
            try {
                byte[] tmp = new byte[64 * 1024];
                while (ds.read(tmp, 0, tmp.length) != C.RESULT_END_OF_INPUT) { /* drain until reconnect */ }
            } catch (DataSourceException ex) {
                changeDetected = ex.reason == PlaybackException.ERROR_CODE_IO_READ_POSITION_OUT_OF_RANGE;
            } finally {
                ds.close();
            }
            assert changeDetected : "P1-11: replaced remote file must fail instead of splicing";

            // 7) P1-12B: Deterministic single-frame slow-drip active-flow telemetry (ZERO Thread.sleep race!)
            final long[] fakeClock = new long[] { 200_000L };
            VodLoadControl.MediaTransferMeter dripMeter = new VodLoadControl.MediaTransferMeter(() -> fakeClock[0]);
            VodLoadControl.LoadingState loading = new VodLoadControl.LoadingState();
            loading.beginInitialOpen(fakeClock[0], 0L, false);

            // Advance fakeClock deterministically inside the client's transfer callback on every wire slice!
            final List<Boolean> timeoutsDuringFrame = new CopyOnWriteArrayList<>();
            final AtomicInteger sliceCallbacks = new AtomicInteger(0);
            androidx.media3.datasource.TransferListener deterministicClockListener =
                    new androidx.media3.datasource.TransferListener() {
                        @Override public void onTransferInitializing(DataSource s, DataSpec d, boolean n) {
                            dripMeter.onTransferInitializing(s, d, n);
                        }
                        @Override public void onTransferStart(DataSource s, DataSpec d, boolean n) {
                            dripMeter.onTransferStart(s, d, n);
                        }
                        @Override public void onBytesTransferred(DataSource s, DataSpec d, boolean n, int bytes) {
                            fakeClock[0] += 2_000L;
                            sliceCallbacks.incrementAndGet();
                            dripMeter.onBytesTransferred(s, d, n, bytes);
                            VodLoadControl.TransferSnapshot snap = dripMeter.snapshot(fakeClock[0]);
                            timeoutsDuringFrame.add(loading.evaluateAndUpdate(
                                    fakeClock[0], snap, Player.STATE_BUFFERING, 0L, false, false));
                        }
                        @Override public void onTransferEnd(DataSource s, DataSpec d, boolean n) {
                            dripMeter.onTransferEnd(s, d, n);
                        }
                    };
            server.dripSliceBytes.set(8192);
            DataSource dripDs = factory.createDataSource();
            dripDs.addTransferListener(deterministicClockListener);
            int dripLen = SmbDataSource.READ_AHEAD_BYTES; // 256 KiB in ONE SMB2 READ frame!
            dripDs.open(new DataSpec.Builder()
                    .setUri(mediaUri).setPosition(0L).setLength(dripLen).setHttpRequestHeaders(headers).build());
            // First 16 KiB read triggers the entire 256 KiB slow-drip SMB frame (32 slices x 2s = 64s > 60s timeout)!
            byte[] part = new byte[16 * 1024];
            assert dripDs.read(part, 0, part.length) == part.length;
            server.dripSliceBytes.set(0);

            VodLoadControl.TransferSnapshot afterFirstFrame = dripMeter.snapshot(fakeClock[0]);
            assert sliceCallbacks.get() >= 30 : "Expected >=30 wire slice callbacks, got " + sliceCallbacks.get();
            assert afterFirstFrame.totalBytes == dripLen : "Expected exact wire total " + dripLen + " got " + afterFirstFrame.totalBytes;
            assert afterFirstFrame.bytesPerSec > 0L : "Expected positive bytesPerSec during active drip";
            assert !timeoutsDuringFrame.isEmpty() && !timeoutsDuringFrame.contains(Boolean.TRUE)
                    : "Slow-drip single SMB frame must NOT false-timeout!";

            // Draining remaining 240 KiB from readAheadBuf MUST NOT double-count totalBytes or fabricate network progress!
            long lastByteBeforeDrain = afterFirstFrame.lastByteProgressMs;
            fakeClock[0] += 5_000L;
            int drained = part.length;
            while (drained < dripLen) {
                int r = dripDs.read(part, 0, part.length);
                if (r == C.RESULT_END_OF_INPUT) break;
                drained += r;
            }
            assert drained == dripLen;
            VodLoadControl.TransferSnapshot afterDrain = dripMeter.snapshot(fakeClock[0]);
            assert afterDrain.totalBytes == dripLen : "Read-ahead buffer copy double-counted totalBytes!";
            assert afterDrain.lastByteProgressMs == lastByteBeforeDrain : "Buffer copy fabricated network progress!";
            dripDs.close();

            // 7B) P1-E / Round-3 P1-01: CLOSE failure (both TCP drop AND live-TCP NTSTATUS error) MUST discard session!
            pool.closeIdle();
            DataSource failCloseDs = factory.createDataSource();
            failCloseDs.open(new DataSpec.Builder()
                    .setUri(mediaUri).setPosition(0L).setLength(4096).setHttpRequestHeaders(headers).build());
            assert failCloseDs.read(new byte[1024], 0, 1024) == 1024;
            server.failNextClose.set(true);
            failCloseDs.close();
            assert pool.getIdleCount() == 0 : "P1-E: session whose CLOSE dropped TCP must be discarded, not pooled";

            // Live-TCP SMB2 CLOSE returning STATUS_USER_SESSION_DELETED (0xC0000203) MUST ALSO discard session!
            DataSource failCloseStatusDs = factory.createDataSource();
            failCloseStatusDs.open(new DataSpec.Builder()
                    .setUri(mediaUri).setPosition(0L).setLength(4096).setHttpRequestHeaders(headers).build());
            assert failCloseStatusDs.read(new byte[1024], 0, 1024) == 1024;
            server.failNextCloseNtStatus.set(SmbProtocol.STATUS_USER_SESSION_DELETED);
            failCloseStatusDs.close();
            assert pool.getIdleCount() == 0 : "Round-3 P1-01: session whose CLOSE returned NTSTATUS error must be discarded";

            // Round-4 P1-01: listDirectoryResult succeeds, then quiet CLOSE returns NTSTATUS error -> session closed & discarded!
            SmbConnectionPool.ServerConfig dirCfg = pool.getRegisteredServer("srv-nas1");
            SmbConnectionPool.Lease dirLease = pool.acquire(dirCfg, "video", 3000, 3000);
            server.failNextCloseNtStatus.set(SmbProtocol.STATUS_USER_SESSION_DELETED);
            SmbProtocol.DirectoryListResult dirAfterFailClose = dirLease.session.listDirectoryResult(dirLease.tree, "", 100);
            assert !dirAfterFailClose.entries.isEmpty();
            assert dirLease.session.isClosed() : "Round-4 P1-01: closeFileQuietly failure must mark session closed";
            dirLease.releaseHealthy();
            assert pool.getIdleCount() == 0 : "Round-4 P1-01: closed session from quiet CLOSE failure must not re-enter idle pool";

            // 7C) Round-3 P1-02: Atomic handoff between releaseHealthy() and unregisterServer() never leaks idle session!
            for (int iter = 0; iter < 12; iter++) {
                pool.registerServer("srv-race", "127.0.0.1", server.port, "password", "WORKGROUP", "alice", "NasPass!2026");
                SmbConnectionPool.ServerConfig raceCfg = pool.getRegisteredServer("srv-race");
                SmbConnectionPool.Lease raceLease = pool.acquire(raceCfg, "video", 3000, 3000);
                CountDownLatch startGate = new CountDownLatch(1);
                Thread releaser = new Thread(() -> {
                    try { startGate.await(); } catch (InterruptedException ignored) {}
                    raceLease.releaseHealthy();
                });
                Thread revoker = new Thread(() -> {
                    try { startGate.await(); } catch (InterruptedException ignored) {}
                    pool.unregisterServer("srv-race");
                });
                releaser.start();
                revoker.start();
                startGate.countDown();
                releaser.join(2000L);
                revoker.join(2000L);
                assert !releaser.isAlive() && !revoker.isAlive();
                assert pool.getIdleCount() == 0 && pool.getActiveLeaseCount() == 0
                        : "Round-3 P1-02: releaseHealthy/unregisterServer race leaked idle or active session (iter=" + iter + ")";
            }

            // 8) P1-09: Deterministic async cancellation during NEGOTIATE + independent failed-open scope cleanup!
            pool.closeIdle();
            SmbDataSource.SlotTracker cancelTracker = new SmbDataSource.SlotTracker();
            // First prove failed open (BAD_SHARE) unregisters scope in finally WITHOUT calling cancelAll()
            boolean badShareFailed = false;
            try {
                DataSource badShareDs = new SmbDataSource.Factory(pool, cancelTracker, "srv-nas1", 3000, 3000, 15).createDataSource();
                badShareDs.open(new DataSpec.Builder()
                        .setUri(Uri.parse("smb://127.0.0.1:" + server.port + "/nonexistent/demo_4k.mkv"))
                        .setHttpRequestHeaders(headers).build());
            } catch (DataSourceException ex) {
                badShareFailed = ex.reason == PlaybackException.ERROR_CODE_IO_FILE_NOT_FOUND;
            }
            assert badShareFailed && cancelTracker.activeCount() == 0
                    : "P1-09: failed open must unregister scope in finally without cancelAll";

            // Now deterministically wait until server receives NEGOTIATE before cancelling!
            CountDownLatch negEntered = new CountDownLatch(1);
            CountDownLatch negRelease = new CountDownLatch(1);
            server.negotiateEnteredLatch = negEntered;
            server.negotiateReleaseLatch = negRelease;
            DataSource slowOpenDs = new SmbDataSource.Factory(pool, cancelTracker, "srv-nas1", 6000, 6000, 15).createDataSource();
            AtomicReference<Throwable> openErr = new AtomicReference<>();
            long t0 = System.nanoTime();
            Thread opener = new Thread(() -> {
                try {
                    slowOpenDs.open(new DataSpec.Builder().setUri(mediaUri).setHttpRequestHeaders(headers).build());
                } catch (Throwable ex) {
                    openErr.set(ex);
                }
            });
            opener.start();
            assert negEntered.await(3, TimeUnit.SECONDS) : "Server never received NEGOTIATE";
            cancelTracker.cancelAll();
            opener.join(2500L);
            negRelease.countDown();
            server.negotiateEnteredLatch = null;
            server.negotiateReleaseLatch = null;
            long elapsedMs = (System.nanoTime() - t0) / 1_000_000L;
            assert !opener.isAlive() && openErr.get() instanceof DataSourceException && elapsedMs < 2000L
                    : "P1-09: cancel during NEGOTIATE did not abort promptly (" + elapsedMs + "ms)";
            assert cancelTracker.activeCount() == 0 && pool.getActiveLeaseCount() == 0;

            // 8B) P1-B: Revoking server during NEGOTIATE aborts handshake BEFORE authenticate() is ever sent!
            pool.closeIdle();
            int authBefore = server.authType3Received.get();
            CountDownLatch revNegEntered = new CountDownLatch(1);
            CountDownLatch revNegRelease = new CountDownLatch(1);
            server.negotiateEnteredLatch = revNegEntered;
            server.negotiateReleaseLatch = revNegRelease;
            DataSource revHandshakeDs = factory.createDataSource();
            AtomicReference<Throwable> revHandshakeErr = new AtomicReference<>();
            Thread revThread = new Thread(() -> {
                try {
                    revHandshakeDs.open(new DataSpec.Builder().setUri(mediaUri).setHttpRequestHeaders(headers).build());
                } catch (Throwable ex) {
                    revHandshakeErr.set(ex);
                }
            });
            revThread.start();
            assert revNegEntered.await(3, TimeUnit.SECONDS) : "Server never received NEGOTIATE for revocation test";
            pool.unregisterServer("srv-nas1"); // Revoke mid-NEGOTIATE!
            revNegRelease.countDown();
            revThread.join(2500L);
            server.negotiateEnteredLatch = null;
            server.negotiateReleaseLatch = null;
            assert !revThread.isAlive() && revHandshakeErr.get() instanceof DataSourceException
                    : "P1-B: mid-NEGOTIATE revocation must fail open";
            assert server.authType3Received.get() == authBefore
                    : "P1-B: revoked server must NEVER send old credentials to authenticate()!";
            assert pool.getActiveLeaseCount() == 0;

            // Re-register for test 9 (mid-playback revocation)
            pool.registerServer("srv-nas1", "127.0.0.1", server.port, "password", "WORKGROUP", "alice", "NasPass!2026");

            // 9) P1-10: Revoking/updating server credentials aborts active reader & blocks reconnect!
            DataSource revDs = factory.createDataSource();
            revDs.open(new DataSpec.Builder().setUri(mediaUri).setPosition(0L).setLength(1024 * 1024)
                    .setHttpRequestHeaders(headers).build());
            assert revDs.read(new byte[1024], 0, 1024) == 1024;
            pool.unregisterServer("srv-nas1"); // Revoke server mid-playback!
            boolean revokedBlocked = false;
            try {
                byte[] big = new byte[SmbDataSource.READ_AHEAD_BYTES];
                // Exhaust read-ahead buffer so next read hits network / reconnect
                while (revDs.read(big, 0, big.length) != C.RESULT_END_OF_INPUT) { /* loop */ }
            } catch (DataSourceException ex) {
                revokedBlocked = ex.reason == PlaybackException.ERROR_CODE_IO_NO_PERMISSION
                        || ex.reason == PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED;
            } finally {
                revDs.close();
            }
            assert revokedBlocked : "P1-10: revoked server must not continue or re-authenticate";

            pool.clearRegistryAndPool();
            assert pool.getIdleCount() == 0 && pool.getActiveLeaseCount() == 0;
        }
    }

    private static int readFully(DataSource ds, byte[] dst) throws IOException {
        int off = 0;
        while (off < dst.length) {
            int n = ds.read(dst, off, dst.length - off);
            if (n == C.RESULT_END_OF_INPUT) break;
            off += n;
        }
        return off;
    }

    public static void main(String[] args) throws Exception {
        testCryptoVectors();
        testUriParsingAndBoundsSafety();
        testProtectionEnforcementDialectsGuestAndCredits();
        testDataSourceSeekRangeReconnectPoolSecurityAndSlowDripTelemetry();
        System.out.println("SmbDataSource & SMB2/SMB3 loopback tests passed (all P0/P1/P2 vectors, 64-bit >4GiB, slow-drip, cancel, revocation)");
    }

    // --- Configurable Loopback SMB2/SMB3 Mock Server ---

    private static final class MockConfig {
        final String expectedUser;
        final String expectedPass;
        int dialect = SmbProtocol.DIALECT_311;
        boolean requireSigning;
        boolean encryptSession;
        boolean encryptTree;
        boolean allowGuest;
        boolean mapUnknownToGuest;
        boolean omitSessionSetupSignature;
        boolean omitReadSignature;
        boolean corruptReadSignature;
        boolean downgradeReadToPlaintext;
        boolean omitPreauthContext;
        boolean corruptPreauthSaltLen;
        boolean corruptReadDataOffset64;
        int asyncReadMode; // 0=sync, 1=pending->async ok, 2=pending->async err, 3=pending->bad asyncId
        int creditsPerGrant = 32;
        boolean enforceCreditLimit;
        boolean paginatedShareEnum;

        MockConfig(String expectedUser, String expectedPass) {
            this.expectedUser = expectedUser;
            this.expectedPass = expectedPass;
        }
    }

    private static final class MockSmbServer implements AutoCloseable {
        final MockConfig cfg;
        final ServerSocket serverSocket;
        final int port;
        final ExecutorService pool = Executors.newCachedThreadPool(r -> {
            Thread t = new Thread(r, "mock-smb");
            t.setDaemon(true);
            return t;
        });
        final Set<Socket> clientSockets = Collections.newSetFromMap(new ConcurrentHashMap<>());
        final AtomicBoolean running = new AtomicBoolean(true);
        final AtomicInteger acceptedConnections = new AtomicInteger();
        final AtomicInteger encryptedTreeConnects = new AtomicInteger();
        final AtomicInteger dropCountdown = new AtomicInteger(0);
        final AtomicInteger forcedDrops = new AtomicInteger(0);
        final AtomicInteger failNextConnects = new AtomicInteger(0);
        final AtomicInteger rejectedConnects = new AtomicInteger(0);
        final AtomicInteger creditViolations = new AtomicInteger(0);
        final AtomicBoolean bumpFileVersionOnNextOpen = new AtomicBoolean(false);
        final AtomicLong currentFileMtime = new AtomicLong(1700000000000L);
        final AtomicInteger delayNegotiateMs = new AtomicInteger(0);
        final AtomicInteger dripSliceBytes = new AtomicInteger(0);
        final AtomicBoolean failNextClose = new AtomicBoolean(false);
        final AtomicInteger failNextCloseNtStatus = new AtomicInteger(0);
        final AtomicInteger authType3Received = new AtomicInteger(0);
        volatile CountDownLatch negotiateEnteredLatch;
        volatile CountDownLatch negotiateReleaseLatch;
        volatile Runnable onServerDripSlice;
        final List<Long> observedReadOffsets = new CopyOnWriteArrayList<>();

        MockSmbServer(MockConfig cfg) throws IOException {
            this.cfg = cfg;
            this.serverSocket = new ServerSocket(0, 16, InetAddress.getByName("127.0.0.1"));
            this.port = serverSocket.getLocalPort();
            pool.submit(() -> {
                while (running.get()) {
                    try {
                        Socket s = serverSocket.accept();
                        if (failNextConnects.getAndUpdate(v -> v > 0 ? v - 1 : 0) > 0) {
                            rejectedConnects.incrementAndGet();
                            s.close();
                            continue;
                        }
                        clientSockets.add(s);
                        acceptedConnections.incrementAndGet();
                        pool.submit(() -> handleClient(s));
                    } catch (IOException ignored) {
                        if (!running.get()) break;
                    }
                }
            });
        }

        private void handleClient(Socket sock) {
            try (Socket s = sock) {
                s.setTcpNoDelay(true);
                DataInputStream in = new DataInputStream(s.getInputStream());
                OutputStream out = s.getOutputStream();

                byte[] preauthHash = new byte[64];
                byte[] serverChallenge = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
                long sessionId = 0x1122334455667788L;
                byte[] signingKey = null;
                byte[] c2sKey = null;
                byte[] s2cKey = null;
                byte[] lastType1 = null;
                byte[] lastType2 = null;
                int serverCreditBalance = 1;
                Map<Integer, String> trees = new HashMap<>();
                int nextTreeId = 10;
                int nextFid = 100;

                while (running.get()) {
                    byte[] wire;
                    try {
                        wire = SmbProtocol.readNetBiosFrame(in);
                    } catch (EOFException eof) {
                        break;
                    }
                    boolean wasEncrypted = wire.length >= 52 && wire[0] == (byte) 0xFD;
                    byte[] req = wasEncrypted ? decryptFromClient(wire, c2sKey) : wire;
                    int cmd = SmbProtocol.getU16(req, 12);
                    int charge = Math.max(1, SmbProtocol.getU16(req, 6));
                    long msgId = SmbProtocol.getU64(req, 24);
                    int treeId = SmbProtocol.getU32(req, 36);
                    int reqFlags = SmbProtocol.getU32(req, 16);

                    if (cfg.enforceCreditLimit) {
                        if (charge > serverCreditBalance) {
                            creditViolations.incrementAndGet();
                            SmbProtocol.writeNetBiosFrame(out,
                                    buildErrorResp(cmd, msgId, sessionId, treeId, 0xC000000D, 0));
                            continue;
                        }
                        serverCreditBalance -= charge;
                    }

                    if (signingKey != null && !wasEncrypted && (reqFlags & SmbProtocol.FLAG_SIGNED) != 0) {
                        verifyClientSignature(req, signingKey, cfg.dialect);
                    }

                    int grant = cfg.creditsPerGrant;
                    if (cfg.enforceCreditLimit) serverCreditBalance += grant;

                    byte[] resp;
                    if (cmd == SmbProtocol.CMD_NEGOTIATE) {
                        CountDownLatch entered = negotiateEnteredLatch;
                        CountDownLatch release = negotiateReleaseLatch;
                        if (entered != null) entered.countDown();
                        if (release != null) release.await(5, TimeUnit.SECONDS);
                        int delay = delayNegotiateMs.get();
                        if (delay > 0) Thread.sleep(delay);
                        if (cfg.dialect == SmbProtocol.DIALECT_311) preauthHash = sha512Update(preauthHash, req);
                        resp = buildNegotiateResponse(msgId, cfg, grant);
                        if (cfg.dialect == SmbProtocol.DIALECT_311) preauthHash = sha512Update(preauthHash, resp);
                        SmbProtocol.writeNetBiosFrame(out, resp);
                        continue;
                    } else if (cmd == SmbProtocol.CMD_SESSION_SETUP) {
                        int secOff = SmbProtocol.getU16(req, SmbProtocol.SMB2_HEADER_SIZE + 12);
                        int secLen = SmbProtocol.getU16(req, SmbProtocol.SMB2_HEADER_SIZE + 14);
                        byte[] ntlm = SmbProtocol.NtlmAuth.extractNtlmFromSpnego(
                                Arrays.copyOfRange(req, secOff, secOff + secLen));
                        int ntlmType = SmbProtocol.getU32(ntlm, 8);
                        if (ntlmType == 1) {
                            if (cfg.dialect == SmbProtocol.DIALECT_311) preauthHash = sha512Update(preauthHash, req);
                            lastType1 = ntlm;
                            lastType2 = buildType2Challenge(serverChallenge);
                            byte[] spnego2 = wrapSpnegoChallenge(lastType2);
                            resp = buildSessionSetupResp(msgId, sessionId,
                                    SmbProtocol.STATUS_MORE_PROCESSING_REQUIRED, 0, spnego2, grant);
                            if (cfg.dialect == SmbProtocol.DIALECT_311) preauthHash = sha512Update(preauthHash, resp);
                            SmbProtocol.writeNetBiosFrame(out, resp);
                            continue;
                        } else {
                            authType3Received.incrementAndGet();
                            if (cfg.dialect == SmbProtocol.DIALECT_311) preauthHash = sha512Update(preauthHash, req);
                            int userLen = SmbProtocol.getU16(ntlm, 36);
                            boolean isAnonReq = userLen == 0;
                            if (isAnonReq && cfg.allowGuest) {
                                resp = buildSessionSetupResp(msgId, sessionId, SmbProtocol.STATUS_SUCCESS,
                                        SmbProtocol.SESSION_FLAG_IS_GUEST, new byte[0], grant);
                                SmbProtocol.writeNetBiosFrame(out, resp);
                                continue;
                            }
                            byte[] sessionKey = verifyType3(lastType1, lastType2, ntlm, serverChallenge,
                                    cfg.expectedUser, cfg.expectedPass);
                            if (sessionKey == null) {
                                if (cfg.mapUnknownToGuest) {
                                    resp = buildSessionSetupResp(msgId, sessionId, SmbProtocol.STATUS_SUCCESS,
                                            SmbProtocol.SESSION_FLAG_IS_GUEST, new byte[0], grant);
                                } else {
                                    resp = buildErrorResp(cmd, msgId, sessionId, treeId, SmbProtocol.STATUS_LOGON_FAILURE, grant);
                                }
                                SmbProtocol.writeNetBiosFrame(out, resp);
                                continue;
                            }
                            if (cfg.dialect == SmbProtocol.DIALECT_210 || cfg.dialect == SmbProtocol.DIALECT_202) {
                                signingKey = Arrays.copyOf(sessionKey, 16);
                            } else if (cfg.dialect == SmbProtocol.DIALECT_300 || cfg.dialect == SmbProtocol.DIALECT_302) {
                                signingKey = SmbProtocol.sp800108Kdf(sessionKey,
                                        "SMB2AESCMAC\0".getBytes(StandardCharsets.US_ASCII),
                                        "SmbSign\0".getBytes(StandardCharsets.US_ASCII), 128);
                            } else {
                                signingKey = SmbProtocol.sp800108Kdf(sessionKey,
                                        "SMBSigningKey\0".getBytes(StandardCharsets.US_ASCII), preauthHash, 128);
                                c2sKey = SmbProtocol.sp800108Kdf(sessionKey,
                                        "SMBC2SCipherKey\0".getBytes(StandardCharsets.US_ASCII), preauthHash, 128);
                                s2cKey = SmbProtocol.sp800108Kdf(sessionKey,
                                        "SMBS2CCipherKey\0".getBytes(StandardCharsets.US_ASCII), preauthHash, 128);
                            }
                            int sFlags = cfg.encryptSession ? SmbProtocol.SESSION_FLAG_ENCRYPT_DATA : 0;
                            resp = buildSessionSetupResp(msgId, sessionId, SmbProtocol.STATUS_SUCCESS, sFlags, new byte[0], grant);
                            if (!cfg.omitSessionSetupSignature && signingKey != null) {
                                signServerPacket(resp, signingKey, cfg.dialect);
                            }
                            SmbProtocol.writeNetBiosFrame(out, resp);
                            continue;
                        }
                    } else if (cmd == SmbProtocol.CMD_TREE_CONNECT) {
                        if (cfg.encryptSession && !wasEncrypted) {
                            resp = buildErrorResp(cmd, msgId, sessionId, 0, SmbProtocol.STATUS_ACCESS_DENIED, grant);
                        } else if (signingKey != null && !wasEncrypted && cfg.dialect == SmbProtocol.DIALECT_311
                                && (reqFlags & SmbProtocol.FLAG_SIGNED) == 0) {
                            resp = buildErrorResp(cmd, msgId, sessionId, 0, SmbProtocol.STATUS_ACCESS_DENIED, grant);
                        } else {
                            if (wasEncrypted) encryptedTreeConnects.incrementAndGet();
                            int pOff = SmbProtocol.getU16(req, SmbProtocol.SMB2_HEADER_SIZE + 4);
                            int pLen = SmbProtocol.getU16(req, SmbProtocol.SMB2_HEADER_SIZE + 6);
                            String unc = new String(req, pOff, pLen, StandardCharsets.UTF_16LE);
                            int lastSlash = unc.lastIndexOf('\\');
                            String share = lastSlash >= 0 ? unc.substring(lastSlash + 1) : unc;
                            if (!"IPC$".equalsIgnoreCase(share) && !"video".equalsIgnoreCase(share) && !"movies".equalsIgnoreCase(share)) {
                                resp = buildErrorResp(cmd, msgId, sessionId, 0, SmbProtocol.STATUS_BAD_NETWORK_NAME, grant);
                            } else {
                                int tid = nextTreeId++;
                                trees.put(tid, share);
                                int shareFlags = (cfg.encryptTree && !"IPC$".equalsIgnoreCase(share))
                                        ? SmbProtocol.SHAREFLAG_ENCRYPT_DATA : 0;
                                byte[] body = new byte[16];
                                SmbProtocol.putU16(body, 0, 16);
                                body[2] = "IPC$".equalsIgnoreCase(share) ? (byte) 2 : (byte) 1;
                                SmbProtocol.putU32(body, 4, shareFlags);
                                resp = buildResp(cmd, msgId, sessionId, tid, SmbProtocol.STATUS_SUCCESS, body, grant);
                            }
                        }
                    } else if (cmd == SmbProtocol.CMD_CREATE) {
                        int nOff = SmbProtocol.getU16(req, SmbProtocol.SMB2_HEADER_SIZE + 44);
                        int nLen = SmbProtocol.getU16(req, SmbProtocol.SMB2_HEADER_SIZE + 46);
                        String path = nLen > 0 ? new String(req, nOff, nLen, StandardCharsets.UTF_16LE) : "";
                        if ("demo_4k.mkv".equalsIgnoreCase(path) && bumpFileVersionOnNextOpen.compareAndSet(true, false)) {
                            currentFileMtime.addAndGet(60_000L);
                        }
                        int fid = nextFid++;
                        byte[] body = new byte[88];
                        SmbProtocol.putU16(body, 0, 89);
                        SmbProtocol.putU64(body, 24, SmbProtocol.utcMsToFiletime(currentFileMtime.get()));
                        long size = ("demo_4k.mkv".equalsIgnoreCase(path)) ? LARGE_VIRTUAL_FILE_SIZE : 0L;
                        SmbProtocol.putU64(body, 48, size);
                        SmbProtocol.putU32(body, 64, fid);
                        resp = buildResp(cmd, msgId, sessionId, treeId, SmbProtocol.STATUS_SUCCESS, body, grant);
                    } else if (cmd == SmbProtocol.CMD_IOCTL) {
                        int inOff = SmbProtocol.getU32(req, SmbProtocol.SMB2_HEADER_SIZE + 24);
                        int inLen = SmbProtocol.getU32(req, SmbProtocol.SMB2_HEADER_SIZE + 28);
                        byte[] inPdu = Arrays.copyOfRange(req, inOff, inOff + inLen);
                        int ptype = inPdu[2] & 0xFF;
                        int reqCallId = inPdu.length >= 16 ? SmbProtocol.getU32(inPdu, 12) : 1;
                        int reqResume = (ptype == 0 && inPdu.length >= 28) ? SmbProtocol.getU32(inPdu, inPdu.length - 4) : 0;
                        byte[] outPdu = (ptype == 11)
                                ? buildMockBindAck(reqCallId)
                                : buildMockNetShareEnumResp(cfg.paginatedShareEnum, reqResume, reqCallId);
                        ByteArrayOutputStream body = new ByteArrayOutputStream(48 + outPdu.length);
                        SmbProtocol.writeU16(body, 49);
                        SmbProtocol.writeU16(body, 0);
                        SmbProtocol.writeU32(body, 0x0011C017);
                        body.write(new byte[16]);
                        SmbProtocol.writeU32(body, SmbProtocol.SMB2_HEADER_SIZE + 48);
                        SmbProtocol.writeU32(body, 0);
                        SmbProtocol.writeU32(body, SmbProtocol.SMB2_HEADER_SIZE + 48);
                        SmbProtocol.writeU32(body, outPdu.length);
                        SmbProtocol.writeU32(body, 0);
                        SmbProtocol.writeU32(body, 0);
                        body.write(outPdu);
                        resp = buildResp(cmd, msgId, sessionId, treeId, SmbProtocol.STATUS_SUCCESS, body.toByteArray(), grant);
                    } else if (cmd == SmbProtocol.CMD_QUERY_DIRECTORY) {
                        byte flags = req[SmbProtocol.SMB2_HEADER_SIZE + 3];
                        if ((flags & 0x01) != 0) {
                            byte[] dirBlob = buildMockDirEntries();
                            ByteArrayOutputStream body = new ByteArrayOutputStream(8 + dirBlob.length);
                            SmbProtocol.writeU16(body, 9);
                            SmbProtocol.writeU16(body, SmbProtocol.SMB2_HEADER_SIZE + 8);
                            SmbProtocol.writeU32(body, dirBlob.length);
                            body.write(dirBlob);
                            resp = buildResp(cmd, msgId, sessionId, treeId, SmbProtocol.STATUS_SUCCESS, body.toByteArray(), grant);
                        } else {
                            resp = buildErrorResp(cmd, msgId, sessionId, treeId, SmbProtocol.STATUS_NO_MORE_FILES, grant);
                        }
                    } else if (cmd == SmbProtocol.CMD_READ) {
                        int cd = dropCountdown.get();
                        if (cd > 0 && dropCountdown.compareAndSet(cd, cd - 1) && cd == 1) {
                            forcedDrops.incrementAndGet();
                            s.close();
                            return;
                        }
                        int reqLen = SmbProtocol.getU32(req, SmbProtocol.SMB2_HEADER_SIZE + 4);
                        long offset = SmbProtocol.getU64(req, SmbProtocol.SMB2_HEADER_SIZE + 8);
                        observedReadOffsets.add(offset);
                        if (offset >= LARGE_VIRTUAL_FILE_SIZE) {
                            resp = buildErrorResp(cmd, msgId, sessionId, treeId, SmbProtocol.STATUS_END_OF_FILE, grant);
                        } else {
                            int avail = (int) Math.min(reqLen, LARGE_VIRTUAL_FILE_SIZE - offset);
                            byte[] data = new byte[avail];
                            for (int i = 0; i < avail; i++) data[i] = expectedByteAt(offset + i);
                            ByteArrayOutputStream body = new ByteArrayOutputStream(16 + avail);
                            SmbProtocol.writeU16(body, 17);
                            body.write(cfg.corruptReadDataOffset64 ? SmbProtocol.SMB2_HEADER_SIZE : SmbProtocol.SMB2_HEADER_SIZE + 16);
                            body.write(0);
                            SmbProtocol.writeU32(body, cfg.corruptReadDataOffset64 ? Math.min(4, avail) : avail);
                            SmbProtocol.writeU32(body, 0);
                            SmbProtocol.writeU32(body, 0);
                            body.write(data);
                            if (cfg.asyncReadMode > 0) {
                                long pendingAsyncId = 0x00000000_00000042L; // High 32 bits == 0, unlike treeId == 10!
                                byte[] pending = buildErrorResp(cmd, msgId, sessionId, 0, SmbProtocol.STATUS_PENDING, 0);
                                SmbProtocol.putU32(pending, 16, SmbProtocol.FLAG_SERVER_TO_REDIR | SmbProtocol.FLAG_ASYNC_COMMAND);
                                SmbProtocol.putU64(pending, 32, pendingAsyncId);
                                SmbProtocol.writeNetBiosFrame(out, pending);
                                long finalAsyncId = (cfg.asyncReadMode == 3) ? 0x00000000_00000099L : pendingAsyncId;
                                if (cfg.asyncReadMode == 2) {
                                    resp = buildErrorResp(cmd, msgId, sessionId, 0, SmbProtocol.STATUS_ACCESS_DENIED, grant);
                                } else {
                                    resp = buildResp(cmd, msgId, sessionId, 0, SmbProtocol.STATUS_SUCCESS, body.toByteArray(), grant);
                                }
                                SmbProtocol.putU32(resp, 16, SmbProtocol.FLAG_SERVER_TO_REDIR | SmbProtocol.FLAG_ASYNC_COMMAND);
                                SmbProtocol.putU64(resp, 32, finalAsyncId);
                            } else {
                                resp = buildResp(cmd, msgId, sessionId, treeId, SmbProtocol.STATUS_SUCCESS, body.toByteArray(), grant);
                            }
                        }
                    } else if (cmd == SmbProtocol.CMD_CLOSE) {
                        if (failNextClose.compareAndSet(true, false)) {
                            s.close();
                            return;
                        }
                        int errStatus = failNextCloseNtStatus.getAndSet(0);
                        if (errStatus != 0) {
                            resp = buildErrorResp(cmd, msgId, sessionId, treeId, errStatus, grant);
                        } else {
                            byte[] body = new byte[60];
                            SmbProtocol.putU16(body, 0, 60);
                            resp = buildResp(cmd, msgId, sessionId, treeId, SmbProtocol.STATUS_SUCCESS, body, grant);
                        }
                    } else if (cmd == SmbProtocol.CMD_TREE_DISCONNECT || cmd == SmbProtocol.CMD_LOGOFF) {
                        byte[] body = new byte[4];
                        SmbProtocol.putU16(body, 0, 4);
                        resp = buildResp(cmd, msgId, sessionId, treeId, SmbProtocol.STATUS_SUCCESS, body, grant);
                    } else {
                        resp = buildErrorResp(cmd, msgId, sessionId, treeId, 0xC0000002, grant);
                    }

                    boolean sendEncrypted = wasEncrypted && !(cmd == SmbProtocol.CMD_READ && cfg.downgradeReadToPlaintext);
                    byte[] wireResp;
                    if (sendEncrypted) {
                        wireResp = encryptToClient(resp, sessionId, s2cKey);
                    } else {
                        boolean shouldSignResp = signingKey != null && (reqFlags & SmbProtocol.FLAG_SIGNED) != 0
                                && !(cmd == SmbProtocol.CMD_READ && cfg.omitReadSignature);
                        if (shouldSignResp) {
                            signServerPacket(resp, signingKey, cfg.dialect);
                            if (cmd == SmbProtocol.CMD_READ && cfg.corruptReadSignature) {
                                resp[48] ^= 0x01;
                            }
                        }
                        wireResp = resp;
                    }

                    int slice = (cmd == SmbProtocol.CMD_READ) ? dripSliceBytes.get() : 0;
                    if (slice > 0) {
                        writeDrippedNetBiosFrame(out, wireResp, slice, onServerDripSlice);
                    } else {
                        SmbProtocol.writeNetBiosFrame(out, wireResp);
                    }
                }
            } catch (Exception ignored) {
            } finally {
                clientSockets.remove(sock);
            }
        }

        private static void writeDrippedNetBiosFrame(OutputStream out, byte[] payload, int slice, Runnable onSlice)
                throws IOException, InterruptedException {
            int len = payload.length;
            out.write(new byte[] { 0, (byte) ((len >>> 16) & 0xFF), (byte) ((len >>> 8) & 0xFF), (byte) (len & 0xFF) });
            out.flush();
            int off = 0;
            while (off < len) {
                int n = Math.min(slice, len - off);
                out.write(payload, off, n);
                out.flush();
                off += n;
                if (onSlice != null) {
                    Thread.sleep(2L); // Give client reader thread chance to observe slice
                    onSlice.run();
                }
            }
        }

        private static byte[] sha512Update(byte[] prev, byte[] msg) throws GeneralSecurityException {
            MessageDigest md = MessageDigest.getInstance("SHA-512");
            md.update(prev);
            md.update(msg);
            return md.digest();
        }

        private static void verifyClientSignature(byte[] pkt, byte[] key, int dialect) throws GeneralSecurityException, IOException {
            byte[] sig = Arrays.copyOfRange(pkt, 48, 64);
            byte[] copy = Arrays.copyOf(pkt, pkt.length);
            Arrays.fill(copy, 48, 64, (byte) 0);
            byte[] expected = computeSig(copy, key, dialect);
            if (!Arrays.equals(sig, expected)) throw new IOException("Bad client signature");
        }

        private static void signServerPacket(byte[] pkt, byte[] key, int dialect) throws GeneralSecurityException {
            SmbProtocol.putU32(pkt, 16, SmbProtocol.getU32(pkt, 16) | SmbProtocol.FLAG_SIGNED);
            Arrays.fill(pkt, 48, 64, (byte) 0);
            byte[] sig = computeSig(pkt, key, dialect);
            System.arraycopy(sig, 0, pkt, 48, 16);
        }

        private static byte[] computeSig(byte[] zeroedPkt, byte[] key, int dialect) throws GeneralSecurityException {
            if (dialect == SmbProtocol.DIALECT_202 || dialect == SmbProtocol.DIALECT_210) {
                Mac hmac = Mac.getInstance("HmacSHA256");
                hmac.init(new SecretKeySpec(key, "HmacSHA256"));
                return Arrays.copyOf(hmac.doFinal(zeroedPkt), 16);
            }
            return SmbProtocol.aes128Cmac(key, zeroedPkt);
        }

        private static byte[] decryptFromClient(byte[] wire, byte[] key) throws GeneralSecurityException {
            byte[] nonce = Arrays.copyOfRange(wire, 20, 32);
            int origLen = SmbProtocol.getU32(wire, 36);
            byte[] ctTag = new byte[origLen + 16];
            System.arraycopy(wire, 52, ctTag, 0, origLen);
            System.arraycopy(wire, 4, ctTag, origLen, 16);
            Cipher gcm = Cipher.getInstance("AES/GCM/NoPadding");
            gcm.init(Cipher.DECRYPT_MODE, new SecretKeySpec(key, "AES"), new GCMParameterSpec(128, nonce));
            gcm.updateAAD(wire, 20, 32);
            return gcm.doFinal(ctTag);
        }

        private static byte[] encryptToClient(byte[] plain, long sessionId, byte[] key) throws GeneralSecurityException {
            byte[] nonce = new byte[12];
            new SecureRandom().nextBytes(nonce);
            byte[] hdr = new byte[52];
            hdr[0] = (byte) 0xFD; hdr[1] = 'S'; hdr[2] = 'M'; hdr[3] = 'B';
            System.arraycopy(nonce, 0, hdr, 20, 12);
            SmbProtocol.putU32(hdr, 36, plain.length);
            SmbProtocol.putU16(hdr, 42, 1);
            SmbProtocol.putU64(hdr, 44, sessionId);
            Cipher gcm = Cipher.getInstance("AES/GCM/NoPadding");
            gcm.init(Cipher.ENCRYPT_MODE, new SecretKeySpec(key, "AES"), new GCMParameterSpec(128, nonce));
            gcm.updateAAD(hdr, 20, 32);
            byte[] ctTag = gcm.doFinal(plain);
            int ctLen = ctTag.length - 16;
            System.arraycopy(ctTag, ctLen, hdr, 4, 16);
            byte[] out = new byte[52 + ctLen];
            System.arraycopy(hdr, 0, out, 0, 52);
            System.arraycopy(ctTag, 0, out, 52, ctLen);
            return out;
        }

        private static byte[] buildNegotiateResponse(long msgId, MockConfig cfg, int grant) {
            ByteArrayOutputStream ctx = new ByteArrayOutputStream();
            int ctxCount = 0;
            if (cfg.dialect == SmbProtocol.DIALECT_311) {
                if (!cfg.omitPreauthContext) {
                    SmbProtocol.writeU16(ctx, SmbProtocol.CTX_PREAUTH_INTEGRITY);
                    SmbProtocol.writeU16(ctx, 6);
                    SmbProtocol.writeU32(ctx, 0);
                    SmbProtocol.writeU16(ctx, 1);
                    SmbProtocol.writeU16(ctx, cfg.corruptPreauthSaltLen ? 32 : 0);
                    SmbProtocol.writeU16(ctx, SmbProtocol.HASH_ALG_SHA512);
                    ctx.write(0); ctx.write(0);
                    ctxCount++;
                }
                SmbProtocol.writeU16(ctx, SmbProtocol.CTX_ENCRYPTION_CAPABILITIES);
                SmbProtocol.writeU16(ctx, 4);
                SmbProtocol.writeU32(ctx, 0);
                SmbProtocol.writeU16(ctx, 1);
                SmbProtocol.writeU16(ctx, SmbProtocol.CIPHER_AES_128_GCM);
                ctxCount++;
            }

            byte[] ctxBytes = ctx.toByteArray();
            ByteArrayOutputStream body = new ByteArrayOutputStream(64 + ctxBytes.length);
            SmbProtocol.writeU16(body, 65);
            SmbProtocol.writeU16(body, SmbProtocol.SEC_SIGNING_ENABLED | (cfg.requireSigning ? SmbProtocol.SEC_SIGNING_REQUIRED : 0));
            SmbProtocol.writeU16(body, cfg.dialect);
            SmbProtocol.writeU16(body, ctxCount);
            body.write(new byte[16], 0, 16);
            SmbProtocol.writeU32(body, SmbProtocol.CAP_LARGE_MTU);
            SmbProtocol.writeU32(body, 1024 * 1024);
            SmbProtocol.writeU32(body, 1024 * 1024);
            SmbProtocol.writeU32(body, 1024 * 1024);
            SmbProtocol.writeU64(body, SmbProtocol.utcMsToFiletime(System.currentTimeMillis()));
            SmbProtocol.writeU64(body, SmbProtocol.utcMsToFiletime(System.currentTimeMillis()));
            SmbProtocol.writeU16(body, 0);
            SmbProtocol.writeU16(body, 0);
            SmbProtocol.writeU32(body, ctxCount > 0 ? SmbProtocol.SMB2_HEADER_SIZE + 64 : 0);
            body.write(ctxBytes, 0, ctxBytes.length);
            return buildResp(SmbProtocol.CMD_NEGOTIATE, msgId, 0L, 0, SmbProtocol.STATUS_SUCCESS, body.toByteArray(), grant);
        }

        private static byte[] buildType2Challenge(byte[] serverChallenge) {
            ByteArrayOutputStream ti = new ByteArrayOutputStream();
            writeAvPair(ti, 0x0001, "NAS1".getBytes(StandardCharsets.UTF_16LE));
            writeAvPair(ti, 0x0003, "nas1.local".getBytes(StandardCharsets.UTF_16LE));
            byte[] ts = new byte[8];
            SmbProtocol.putU64(ts, 0, SmbProtocol.utcMsToFiletime(1700000000000L));
            writeAvPair(ti, 0x0007, ts);
            writeAvPair(ti, 0x0000, new byte[0]);
            byte[] tiBytes = ti.toByteArray();

            byte[] msg = new byte[56 + tiBytes.length];
            byte[] sig = new byte[] { 'N', 'T', 'L', 'M', 'S', 'S', 'P', 0 };
            System.arraycopy(sig, 0, msg, 0, 8);
            SmbProtocol.putU32(msg, 8, 2);
            SmbProtocol.putU32(msg, 20, 0xE2888215);
            System.arraycopy(serverChallenge, 0, msg, 24, 8);
            SmbProtocol.putU16(msg, 40, tiBytes.length);
            SmbProtocol.putU16(msg, 42, tiBytes.length);
            SmbProtocol.putU32(msg, 44, 56);
            System.arraycopy(tiBytes, 0, msg, 56, tiBytes.length);
            return msg;
        }

        private static void writeAvPair(ByteArrayOutputStream out, int id, byte[] val) {
            SmbProtocol.writeU16(out, id);
            SmbProtocol.writeU16(out, val.length);
            out.write(val, 0, val.length);
        }

        private static byte[] wrapSpnegoChallenge(byte[] type2) {
            ByteArrayOutputStream out = new ByteArrayOutputStream(type2.length + 12);
            out.write(0xA1); out.write(0x82);
            int innerLen = type2.length + 8;
            out.write((innerLen >>> 8) & 0xFF); out.write(innerLen & 0xFF);
            out.write(0x30); out.write(0x82);
            int seqLen = type2.length + 4;
            out.write((seqLen >>> 8) & 0xFF); out.write(seqLen & 0xFF);
            out.write(0x04); out.write(0x82);
            out.write((type2.length >>> 8) & 0xFF); out.write(type2.length & 0xFF);
            out.write(type2, 0, type2.length);
            return out.toByteArray();
        }

        private static byte[] verifyType3(byte[] type1, byte[] type2, byte[] type3,
                byte[] serverChallenge, String expectedUser, String expectedPass) throws GeneralSecurityException {
            int ntLen = SmbProtocol.getU16(type3, 20);
            int ntOff = SmbProtocol.getU32(type3, 24);
            int domLen = SmbProtocol.getU16(type3, 28);
            int domOff = SmbProtocol.getU32(type3, 32);
            int usrLen = SmbProtocol.getU16(type3, 36);
            int usrOff = SmbProtocol.getU32(type3, 40);
            int keyLen = SmbProtocol.getU16(type3, 52);
            int keyOff = SmbProtocol.getU32(type3, 56);
            String domain = new String(type3, domOff, domLen, StandardCharsets.UTF_16LE);
            String user = new String(type3, usrOff, usrLen, StandardCharsets.UTF_16LE);
            if (!expectedUser.equalsIgnoreCase(user) || ntLen < 16) return null;

            byte[] ntProof = Arrays.copyOfRange(type3, ntOff, ntOff + 16);
            byte[] clientBlob = Arrays.copyOfRange(type3, ntOff + 16, ntOff + ntLen);
            byte[] ntHash = SmbProtocol.md4(expectedPass.getBytes(StandardCharsets.UTF_16LE));
            Mac mac = Mac.getInstance("HmacMD5");
            mac.init(new SecretKeySpec(ntHash, "HmacMD5"));
            byte[] respKey = mac.doFinal((user.toUpperCase(Locale.ROOT) + domain).getBytes(StandardCharsets.UTF_16LE));

            mac.init(new SecretKeySpec(respKey, "HmacMD5"));
            mac.update(serverChallenge);
            mac.update(clientBlob);
            if (!Arrays.equals(ntProof, mac.doFinal())) return null;

            mac.init(new SecretKeySpec(respKey, "HmacMD5"));
            byte[] sessionBaseKey = mac.doFinal(ntProof);
            byte[] exportedKey = keyLen == 16
                    ? SmbProtocol.rc4(sessionBaseKey, Arrays.copyOfRange(type3, keyOff, keyOff + 16))
                    : sessionBaseKey;

            byte[] sentMic = Arrays.copyOfRange(type3, 72, 88);
            byte[] zeroMicType3 = Arrays.copyOf(type3, type3.length);
            Arrays.fill(zeroMicType3, 72, 88, (byte) 0);
            mac.init(new SecretKeySpec(exportedKey, "HmacMD5"));
            mac.update(type1);
            mac.update(type2);
            mac.update(zeroMicType3);
            if (!Arrays.equals(sentMic, mac.doFinal())) return null;
            return exportedKey;
        }

        private static byte[] buildSessionSetupResp(long msgId, long sessionId, int status, int flags, byte[] secBuf, int grant) {
            ByteArrayOutputStream body = new ByteArrayOutputStream(8 + secBuf.length);
            SmbProtocol.writeU16(body, 9);
            SmbProtocol.writeU16(body, flags);
            SmbProtocol.writeU16(body, SmbProtocol.SMB2_HEADER_SIZE + 8);
            SmbProtocol.writeU16(body, secBuf.length);
            body.write(secBuf, 0, secBuf.length);
            return buildResp(SmbProtocol.CMD_SESSION_SETUP, msgId, sessionId, 0, status, body.toByteArray(), grant);
        }

        private static byte[] buildMockBindAck(int callId) {
            byte[] pdu = new byte[36];
            pdu[0] = 5; pdu[1] = 0; pdu[2] = 12; pdu[3] = 0x03;
            SmbProtocol.putU32(pdu, 4, 0x10);
            SmbProtocol.putU16(pdu, 8, 36);
            SmbProtocol.putU32(pdu, 12, callId);
            SmbProtocol.putU16(pdu, 24, 0); // sec_addr len=0 -> result list at 28
            pdu[28] = 1; // n_results = 1
            SmbProtocol.putU16(pdu, 32, 0); // acceptance
            return pdu;
        }

        private static byte[] buildMockNetShareEnumResp(boolean paginated, int reqResume, int callId) {
            ByteArrayOutputStream stub = new ByteArrayOutputStream();
            SmbProtocol.writeU32(stub, 1); SmbProtocol.writeU32(stub, 1);
            if (paginated && reqResume == 0) {
                // Page 1: "video" with ERROR_MORE_DATA (234) and resumeHandle = 1
                SmbProtocol.writeU32(stub, 0x20000); SmbProtocol.writeU32(stub, 1);
                SmbProtocol.writeU32(stub, 0x20004); SmbProtocol.writeU32(stub, 1);
                SmbProtocol.writeU32(stub, 0x20008); SmbProtocol.writeU32(stub, 0); SmbProtocol.writeU32(stub, 0x2000C);
                writeNdrString(stub, "video");
                writeNdrString(stub, "NAS Media");
                SmbProtocol.writeU32(stub, 3); // TotalEntries
                SmbProtocol.writeU32(stub, 0x20020); // ResumeHandle referent != 0
                SmbProtocol.writeU32(stub, 1); // ResumeHandle = 1
                SmbProtocol.writeU32(stub, 234); // Win32 ERROR_MORE_DATA
            } else if (paginated) {
                // Page 2: "movies" + "IPC$" with ERROR_SUCCESS (0)
                SmbProtocol.writeU32(stub, 0x20000); SmbProtocol.writeU32(stub, 2);
                SmbProtocol.writeU32(stub, 0x20004); SmbProtocol.writeU32(stub, 2);
                SmbProtocol.writeU32(stub, 0x20010); SmbProtocol.writeU32(stub, 0); SmbProtocol.writeU32(stub, 0);
                SmbProtocol.writeU32(stub, 0x20014); SmbProtocol.writeU32(stub, 0x80000003); SmbProtocol.writeU32(stub, 0);
                writeNdrString(stub, "movies");
                writeNdrString(stub, "IPC$");
                SmbProtocol.writeU32(stub, 3); // TotalEntries
                SmbProtocol.writeU32(stub, 0); // ResumeHandle ptr NULL
                SmbProtocol.writeU32(stub, 0); // Win32 ERROR_SUCCESS
            } else {
                SmbProtocol.writeU32(stub, 0x20000); SmbProtocol.writeU32(stub, 3);
                SmbProtocol.writeU32(stub, 0x20004); SmbProtocol.writeU32(stub, 3);
                SmbProtocol.writeU32(stub, 0x20008); SmbProtocol.writeU32(stub, 0); SmbProtocol.writeU32(stub, 0x2000C);
                SmbProtocol.writeU32(stub, 0x20010); SmbProtocol.writeU32(stub, 0); SmbProtocol.writeU32(stub, 0);
                SmbProtocol.writeU32(stub, 0x20014); SmbProtocol.writeU32(stub, 0x80000003); SmbProtocol.writeU32(stub, 0);
                writeNdrString(stub, "video");
                writeNdrString(stub, "NAS Media");
                writeNdrString(stub, "movies");
                writeNdrString(stub, "IPC$");
                SmbProtocol.writeU32(stub, 3); // TotalEntries
                SmbProtocol.writeU32(stub, 0); // ResumeHandle ptr NULL
                SmbProtocol.writeU32(stub, 0); // Win32 ERROR_SUCCESS
            }

            byte[] stubBytes = stub.toByteArray();
            ByteArrayOutputStream pdu = new ByteArrayOutputStream(24 + stubBytes.length);
            pdu.write(5); pdu.write(0); pdu.write(2); pdu.write(0x03);
            SmbProtocol.writeU32(pdu, 0x10);
            SmbProtocol.writeU16(pdu, 24 + stubBytes.length);
            SmbProtocol.writeU16(pdu, 0);
            SmbProtocol.writeU32(pdu, callId);
            SmbProtocol.writeU32(pdu, stubBytes.length);
            SmbProtocol.writeU16(pdu, 0);
            SmbProtocol.writeU16(pdu, 0);
            pdu.write(stubBytes, 0, stubBytes.length);
            return pdu.toByteArray();
        }

        private static void writeNdrString(ByteArrayOutputStream out, String val) {
            while (out.size() % 4 != 0) out.write(0);
            String s = val + "\0";
            SmbProtocol.writeU32(out, s.length());
            SmbProtocol.writeU32(out, 0);
            SmbProtocol.writeU32(out, s.length());
            byte[] b = s.getBytes(StandardCharsets.UTF_16LE);
            out.write(b, 0, b.length);
            while (out.size() % 4 != 0) out.write(0);
        }

        private static byte[] buildMockDirEntries() {
            byte[] e1 = buildDirEntry("VR180", true, 0L, false);
            byte[] e2 = buildDirEntry("demo_4k.mkv", false, LARGE_VIRTUAL_FILE_SIZE, false);
            byte[] e3 = buildDirEntry("@eaDir", true, 0L, true);
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            out.write(e1, 0, e1.length);
            out.write(e2, 0, e2.length);
            out.write(e3, 0, e3.length);
            return out.toByteArray();
        }

        private static byte[] buildDirEntry(String name, boolean isDir, long size, boolean isLast) {
            byte[] nameBytes = name.getBytes(StandardCharsets.UTF_16LE);
            int total = (64 + nameBytes.length + 7) & ~7;
            byte[] b = new byte[total];
            SmbProtocol.putU32(b, 0, isLast ? 0 : total);
            SmbProtocol.putU64(b, 24, SmbProtocol.utcMsToFiletime(1700000000000L));
            SmbProtocol.putU64(b, 40, size);
            SmbProtocol.putU32(b, 56, isDir ? 0x10 : 0x20);
            SmbProtocol.putU32(b, 60, nameBytes.length);
            System.arraycopy(nameBytes, 0, b, 64, nameBytes.length);
            return b;
        }

        private static byte[] buildResp(int cmd, long msgId, long sessionId, int treeId, int status, byte[] body, int grant) {
            byte[] pkt = new byte[SmbProtocol.SMB2_HEADER_SIZE + body.length];
            pkt[0] = (byte) 0xFE; pkt[1] = 'S'; pkt[2] = 'M'; pkt[3] = 'B';
            SmbProtocol.putU16(pkt, 4, SmbProtocol.SMB2_HEADER_SIZE);
            SmbProtocol.putU16(pkt, 6, 1);
            SmbProtocol.putU32(pkt, 8, status);
            SmbProtocol.putU16(pkt, 12, cmd);
            SmbProtocol.putU16(pkt, 14, grant);
            SmbProtocol.putU32(pkt, 16, SmbProtocol.FLAG_SERVER_TO_REDIR);
            SmbProtocol.putU64(pkt, 24, msgId);
            SmbProtocol.putU32(pkt, 36, treeId);
            SmbProtocol.putU64(pkt, 40, sessionId);
            System.arraycopy(body, 0, pkt, SmbProtocol.SMB2_HEADER_SIZE, body.length);
            return pkt;
        }

        private static byte[] buildErrorResp(int cmd, long msgId, long sessionId, int treeId, int status, int grant) {
            byte[] body = new byte[9];
            SmbProtocol.putU16(body, 0, 9);
            return buildResp(cmd, msgId, sessionId, treeId, status, body, grant);
        }

        @Override
        public void close() {
            running.set(false);
            try { serverSocket.close(); } catch (IOException ignored) {}
            for (Socket s : clientSockets) {
                try { s.close(); } catch (IOException ignored) {}
            }
            clientSockets.clear();
            pool.shutdownNow();
        }
    }
}
