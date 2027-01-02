package com.abplayer.xr;

import java.io.ByteArrayOutputStream;
import java.io.Closeable;
import java.io.DataInputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.function.IntConsumer;
import javax.crypto.Cipher;
import javax.crypto.Mac;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/**
 * Pure-Java SMB2/SMB3.1.1 client protocol implementation (zero third-party dependencies).
 *
 * Supported wire capabilities:
 * - Dialects: SMB 2.0.2, 2.1, 3.0, 3.0.2, 3.1.1 (with SHA-512 preauth integrity & AES-128-GCM).
 * - Auth: SPNEGO + NTLMv2 (pure-Java MD4 + HMAC-MD5 + RC4 KEY_EXCH + MIC) and explicit Guest/Anonymous.
 * - Signing: SMB2 HMAC-SHA256 & SMB3 SP800-108 KDF + AES-128-CMAC (RFC 4493), enforced strictly on
 *   inbound responses whenever signing is required or requested.
 * - Encryption: SMB 3.1.1 Transform Header (0xFDSMB) AES-128-GCM (session-level & share-level),
 *   rejecting plaintext responses to encrypted requests.
 * - Operations: NEGOTIATE, SESSION_SETUP, LOGOFF, TREE_CONNECT, TREE_DISCONNECT,
 *   CREATE, CLOSE, READ (64-bit random offset + multi-credit large MTU + streaming wire progress),
 *   IOCTL, QUERY_DIRECTORY, and IPC$/srvsvc DCE/RPC NetShareEnumAll (opnum 15).
 *
 * Security invariants:
 * - Never includes passwords, NT hashes, or session/signing keys in exception messages or logs.
 * - Strictly rejects path traversal segments (.., /, :, NUL, control chars) before sending CREATE.
 * - Strictly rejects unintended password->Guest downgrades.
 */
final class SmbProtocol {
    static final int DEFAULT_PORT = 445;
    static final int SMB2_HEADER_SIZE = 64;
    static final int TRANSFORM_HEADER_SIZE = 52;
    static final int MAX_FRAME_BYTES = 16 * 1024 * 1024;
    static final int MAX_READ_CHUNK_BYTES = 1024 * 1024;
    static final int MIN_READ_CHUNK_BYTES = 65536;
    private static final int WIRE_SLICE_BYTES = 8192;

    // Dialects
    static final int DIALECT_202 = 0x0202;
    static final int DIALECT_210 = 0x0210;
    static final int DIALECT_300 = 0x0300;
    static final int DIALECT_302 = 0x0302;
    static final int DIALECT_311 = 0x0311;

    // Commands
    static final int CMD_NEGOTIATE = 0x0000;
    static final int CMD_SESSION_SETUP = 0x0001;
    static final int CMD_LOGOFF = 0x0002;
    static final int CMD_TREE_CONNECT = 0x0003;
    static final int CMD_TREE_DISCONNECT = 0x0004;
    static final int CMD_CREATE = 0x0005;
    static final int CMD_CLOSE = 0x0006;
    static final int CMD_READ = 0x0008;
    static final int CMD_IOCTL = 0x000B;
    static final int CMD_QUERY_DIRECTORY = 0x000E;

    // Header flags
    static final int FLAG_SERVER_TO_REDIR = 0x00000001;
    static final int FLAG_ASYNC_COMMAND = 0x00000002;
    static final int FLAG_SIGNED = 0x00000008;

    // Capabilities / security / session / share flags
    static final int SEC_SIGNING_ENABLED = 0x0001;
    static final int SEC_SIGNING_REQUIRED = 0x0002;
    static final int CAP_LARGE_MTU = 0x00000004;
    static final int CAP_ENCRYPTION = 0x00000040;
    static final int SESSION_FLAG_IS_GUEST = 0x0001;
    static final int SESSION_FLAG_IS_NULL = 0x0002;
    static final int SESSION_FLAG_ENCRYPT_DATA = 0x0004;
    static final int SHAREFLAG_ENCRYPT_DATA = 0x00000800;

    // Negotiate contexts (SMB 3.1.1)
    static final int CTX_PREAUTH_INTEGRITY = 0x0001;
    static final int CTX_ENCRYPTION_CAPABILITIES = 0x0002;
    static final int HASH_ALG_SHA512 = 0x0001;
    static final int CIPHER_AES_128_CCM = 0x0001;
    static final int CIPHER_AES_128_GCM = 0x0002;

    // NTSTATUS
    static final int STATUS_SUCCESS = 0x00000000;
    static final int STATUS_PENDING = 0x00000103;
    static final int STATUS_NO_MORE_FILES = 0x80000006;
    static final int STATUS_BUFFER_OVERFLOW = 0x80000005;
    static final int STATUS_END_OF_FILE = 0xC0000011;
    static final int STATUS_MORE_PROCESSING_REQUIRED = 0xC0000016;
    static final int STATUS_ACCESS_DENIED = 0xC0000022;
    static final int STATUS_OBJECT_NAME_NOT_FOUND = 0xC0000034;
    static final int STATUS_OBJECT_PATH_NOT_FOUND = 0xC000003A;
    static final int STATUS_LOGON_FAILURE = 0xC000006D;
    static final int STATUS_PASSWORD_EXPIRED = 0xC0000071;
    static final int STATUS_ACCOUNT_DISABLED = 0xC0000072;
    static final int STATUS_INSUFFICIENT_RESOURCES = 0xC000009A;
    static final int STATUS_IO_TIMEOUT = 0xC00000B5;
    static final int STATUS_NETWORK_NAME_DELETED = 0xC00000C9;
    static final int STATUS_BAD_NETWORK_NAME = 0xC00000CC;
    static final int STATUS_FILE_CLOSED = 0xC0000128;
    static final int STATUS_USER_SESSION_DELETED = 0xC0000203;
    static final int STATUS_CONNECTION_DISCONNECTED = 0xC000020C;
    static final int STATUS_CONNECTION_RESET = 0xC000020D;
    static final int STATUS_ACCOUNT_LOCKED_OUT = 0xC0000234;
    static final int STATUS_NETWORK_SESSION_EXPIRED = 0xC000035C;

    // Access / share / create flags
    private static final int FILE_READ_DATA = 0x00000001;
    private static final int FILE_WRITE_DATA = 0x00000002;
    private static final int FILE_LIST_DIRECTORY = 0x00000001;
    private static final int FILE_READ_ATTRIBUTES = 0x00000080;
    private static final int SYNCHRONIZE = 0x00100000;
    private static final int FILE_SHARE_ALL = 0x00000007;
    private static final int FILE_OPEN = 0x00000001;
    private static final int FILE_DIRECTORY_FILE = 0x00000001;
    private static final int FILE_NON_DIRECTORY_FILE = 0x00000040;
    private static final int FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private static final int FILE_INFO_CLASS_DIRECTORY = 0x01;
    private static final int FSCTL_PIPE_TRANSCEIVE = 0x0011C017;
    private static final long FILETIME_EPOCH_DIFF_100NS = 116444736000000000L;

    private static final SecureRandom RNG = new SecureRandom();

    private SmbProtocol() {}

    /** Cooperative cancellation handle able to abort TCP connect & in-flight socket I/O immediately. */
    static final class CancelHandle {
        private final AtomicBoolean cancelled = new AtomicBoolean(false);
        private volatile Closeable activeCloseable;

        boolean isCancelled() {
            return cancelled.get();
        }

        void attach(Closeable c) throws IOException {
            activeCloseable = c;
            if (cancelled.get()) {
                activeCloseable = null;
                if (c != null) {
                    try { c.close(); } catch (IOException ignored) {}
                }
                throw new SmbException(ErrorKind.CANCELLED, 0, "SMB operation cancelled");
            }
        }

        void detach(Closeable c) {
            if (activeCloseable == c) activeCloseable = null;
        }

        void checkCancelled() throws IOException {
            if (cancelled.get()) {
                throw new SmbException(ErrorKind.CANCELLED, 0, "SMB operation cancelled");
            }
        }

        void cancel() {
            cancelled.set(true);
            Closeable c = activeCloseable;
            activeCloseable = null;
            if (c != null) {
                try { c.close(); } catch (IOException ignored) {}
            }
        }
    }

    enum ErrorKind {
        AUTH,
        ACCESS_DENIED,
        NOT_FOUND,
        BAD_SHARE,
        TRANSIENT_SESSION,
        PROTOCOL,
        UNSUPPORTED_ENCRYPTION,
        INVALID_PATH,
        CANCELLED
    }

    static final class SmbException extends IOException {
        private static final long serialVersionUID = 1L;
        final int ntStatus;
        final ErrorKind kind;

        SmbException(ErrorKind kind, int ntStatus, String safeMessage) {
            super(safeMessage);
            this.kind = kind;
            this.ntStatus = ntStatus;
        }

        SmbException(ErrorKind kind, int ntStatus, String safeMessage, Throwable cause) {
            super(safeMessage, cause);
            this.kind = kind;
            this.ntStatus = ntStatus;
        }

        boolean isRetryable() {
            if (kind == ErrorKind.CANCELLED) return false;
            return kind == ErrorKind.TRANSIENT_SESSION || isRetryableNtStatus(ntStatus);
        }
    }

    static boolean isRetryableNtStatus(int status) {
        return status == STATUS_USER_SESSION_DELETED
                || status == STATUS_NETWORK_NAME_DELETED
                || status == STATUS_FILE_CLOSED
                || status == STATUS_NETWORK_SESSION_EXPIRED
                || status == STATUS_CONNECTION_DISCONNECTED
                || status == STATUS_CONNECTION_RESET
                || status == STATUS_IO_TIMEOUT
                || status == STATUS_INSUFFICIENT_RESOURCES;
    }

    static ErrorKind classifyNtStatus(int status) {
        if (status == STATUS_LOGON_FAILURE || status == STATUS_ACCOUNT_LOCKED_OUT
                || status == STATUS_ACCOUNT_DISABLED || status == STATUS_PASSWORD_EXPIRED) {
            return ErrorKind.AUTH;
        }
        if (status == STATUS_ACCESS_DENIED) return ErrorKind.ACCESS_DENIED;
        if (status == STATUS_OBJECT_NAME_NOT_FOUND || status == STATUS_OBJECT_PATH_NOT_FOUND) {
            return ErrorKind.NOT_FOUND;
        }
        if (status == STATUS_BAD_NETWORK_NAME) return ErrorKind.BAD_SHARE;
        if (isRetryableNtStatus(status)) return ErrorKind.TRANSIENT_SESSION;
        return ErrorKind.PROTOCOL;
    }

    static final class ShareInfo {
        final String name;
        final int type;
        final String remark;
        ShareInfo(String name, int type, String remark) {
            this.name = name;
            this.type = type;
            this.remark = remark;
        }
        boolean isDiskShare() {
            return (type & 0x0FFFFFFF) == 0 && (type & 0x80000000) == 0
                    && name != null && !name.isEmpty() && !name.endsWith("$");
        }
    }

    static final class DirEntry {
        final String name;
        final boolean isDirectory;
        final long sizeBytes;
        final long modifiedUtcMs;
        DirEntry(String name, boolean isDirectory, long sizeBytes, long modifiedUtcMs) {
            this.name = name;
            this.isDirectory = isDirectory;
            this.sizeBytes = sizeBytes;
            this.modifiedUtcMs = modifiedUtcMs;
        }
    }

    static final class DirectoryListResult {
        final List<DirEntry> entries;
        final boolean truncated;
        DirectoryListResult(List<DirEntry> entries, boolean truncated) {
            this.entries = entries;
            this.truncated = truncated;
        }
    }

    static final class TreeHandle {
        final String shareName;
        final int treeId;
        final boolean encryptData;
        TreeHandle(String shareName, int treeId, boolean encryptData) {
            this.shareName = shareName;
            this.treeId = treeId;
            this.encryptData = encryptData;
        }
    }

    static final class FileHandle {
        final byte[] fileId; // 16 bytes
        final long fileSize;
        final long modifiedUtcMs;
        FileHandle(byte[] fileId, long fileSize, long modifiedUtcMs) {
            this.fileId = fileId;
            this.fileSize = fileSize;
            this.modifiedUtcMs = modifiedUtcMs;
        }
    }

    static final class ProbeInfo {
        final int dialect;
        final String netbiosName;
        final String dnsName;
        ProbeInfo(int dialect, String netbiosName, String dnsName) {
            this.dialect = dialect;
            this.netbiosName = netbiosName == null ? "" : netbiosName;
            this.dnsName = dnsName == null ? "" : dnsName;
        }
    }

    static boolean validRange(int totalLen, int offset, int length) {
        return totalLen >= 0 && offset >= 0 && length >= 0
                && offset <= totalLen && length <= totalLen - offset;
    }

    /**
     * Converts a forward-slash relative path ("dir/sub/file.mp4") into SMB2 backslash path
     * ("dir\\sub\\file.mp4") while strictly rejecting traversal, control characters, and ADS colons.
     */
    static String toSafeSmbBackslashPath(String relativePath) throws SmbException {
        if (relativePath == null || relativePath.isEmpty()) return "";
        if (relativePath.length() > 1024) {
            throw new SmbException(ErrorKind.INVALID_PATH, 0, "SMB path exceeds length limit");
        }
        String unified = relativePath.replace('\\', '/');
        String[] parts = unified.split("/");
        StringBuilder sb = new StringBuilder(unified.length());
        int depth = 0;
        for (String seg : parts) {
            if (seg.isEmpty()) continue;
            if (".".equals(seg) || "..".equals(seg)) {
                throw new SmbException(ErrorKind.INVALID_PATH, 0, "SMB path traversal rejected");
            }
            for (int i = 0; i < seg.length(); i++) {
                char c = seg.charAt(i);
                if (c < 0x20 || c == 0x7F || c == ':' || c == '*' || c == '?'
                        || c == '"' || c == '<' || c == '>' || c == '|') {
                    throw new SmbException(ErrorKind.INVALID_PATH, 0, "SMB path contains illegal character");
                }
            }
            if (++depth > 32) {
                throw new SmbException(ErrorKind.INVALID_PATH, 0, "SMB path exceeds depth limit");
            }
            if (sb.length() > 0) sb.append('\\');
            sb.append(seg);
        }
        return sb.toString();
    }

    static String validateShareName(String share) throws SmbException {
        if (share == null) throw new SmbException(ErrorKind.INVALID_PATH, 0, "Empty SMB share");
        String s = share.trim();
        if (s.isEmpty() || s.length() > 128 || ".".equals(s) || "..".equals(s)) {
            throw new SmbException(ErrorKind.INVALID_PATH, 0, "Invalid SMB share name");
        }
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            if (c < 0x20 || c == 0x7F || c == '/' || c == '\\' || c == ':' || c == '*'
                    || c == '?' || c == '"' || c == '<' || c == '>' || c == '|') {
                throw new SmbException(ErrorKind.INVALID_PATH, 0, "Illegal character in SMB share name");
            }
        }
        return s;
    }

    private static boolean isSupportedDialect(int d) {
        return d == DIALECT_202 || d == DIALECT_210 || d == DIALECT_300 || d == DIALECT_302 || d == DIALECT_311;
    }

    static final class Session implements Closeable {
        private final String host;
        private final int port;
        private final Socket socket;
        private final DataInputStream in;
        private final OutputStream out;
        private final byte[] clientGuid = new byte[16];

        private int dialect = DIALECT_202;
        private int maxReadSize = MIN_READ_CHUNK_BYTES;
        private int maxTransactSize = MIN_READ_CHUNK_BYTES;
        private int serverCapabilities;
        private boolean serverSigningRequired;
        private int selectedCipher;
        private boolean preauthContextVerified;
        private long sessionId;
        private long nextMessageId;
        private int credits = 1;
        private byte[] preauthHash = new byte[64];
        private byte[] signingKey;
        private byte[] encryptionKey;
        private byte[] decryptionKey;
        private boolean signingActive;
        private boolean encryptSession;
        private boolean authenticated;
        private volatile boolean closed;

        Session(String host, int port, int connectTimeoutMs, int readTimeoutMs) throws IOException {
            this(host, port, connectTimeoutMs, readTimeoutMs, null);
        }

        Session(String host, int port, int connectTimeoutMs, int readTimeoutMs, CancelHandle cancelHandle) throws IOException {
            this.host = host;
            this.port = port > 0 ? port : DEFAULT_PORT;
            RNG.nextBytes(this.clientGuid);
            Socket sock = new Socket();
            try {
                if (cancelHandle != null) cancelHandle.attach(sock);
                sock.setTcpNoDelay(true);
                sock.setReceiveBufferSize(512 * 1024);
                sock.setSoTimeout(Math.max(1000, readTimeoutMs));
                sock.connect(new InetSocketAddress(this.host, this.port), Math.max(500, connectTimeoutMs));
                if (cancelHandle != null) cancelHandle.checkCancelled();
                this.socket = sock;
                this.in = new DataInputStream(sock.getInputStream());
                this.out = sock.getOutputStream();
            } catch (Throwable ex) {
                try { sock.close(); } catch (IOException ignored) {}
                if (cancelHandle != null) cancelHandle.detach(sock);
                if (ex instanceof IOException) throw (IOException) ex;
                throw new SmbException(ErrorKind.PROTOCOL, 0, "SMB socket initialization failed", ex);
            }
        }

        int getDialect() { return dialect; }
        int getMaxReadSize() { return maxReadSize; }
        int getCredits() { return credits; }
        boolean isEncryptSession() { return encryptSession; }
        boolean isClosed() { return closed || socket.isClosed(); }

        void negotiate() throws IOException {
            int[] dialects = new int[] { DIALECT_202, DIALECT_210, DIALECT_300, DIALECT_302, DIALECT_311 };
            byte[] preauthSalt = new byte[32];
            RNG.nextBytes(preauthSalt);

            // Context 1: SMB2_PREAUTH_INTEGRITY_CAPABILITIES (SHA-512)
            ByteArrayOutputStream ctx1Data = new ByteArrayOutputStream();
            writeU16(ctx1Data, 1); // HashAlgorithmCount
            writeU16(ctx1Data, preauthSalt.length);
            writeU16(ctx1Data, HASH_ALG_SHA512);
            ctx1Data.write(preauthSalt);
            byte[] ctx1 = buildNegotiateContext(CTX_PREAUTH_INTEGRITY, ctx1Data.toByteArray());

            // Context 2: SMB2_ENCRYPTION_CAPABILITIES (advertise ONLY implemented AES-128-GCM)
            ByteArrayOutputStream ctx2Data = new ByteArrayOutputStream();
            writeU16(ctx2Data, 1); // CipherCount
            writeU16(ctx2Data, CIPHER_AES_128_GCM);
            byte[] ctx2 = buildNegotiateContext(CTX_ENCRYPTION_CAPABILITIES, ctx2Data.toByteArray());

            ByteArrayOutputStream body = new ByteArrayOutputStream();
            writeU16(body, 36); // StructureSize
            writeU16(body, dialects.length);
            writeU16(body, SEC_SIGNING_ENABLED);
            writeU16(body, 0); // Reserved
            // Do not set SMB 3.0 CCM CAP_ENCRYPTION here; SMB 3.1.1 negotiates AES-GCM via context.
            writeU32(body, CAP_LARGE_MTU);
            body.write(clientGuid);

            int dialectsBytes = dialects.length * 2;
            int rawCtxOffset = SMB2_HEADER_SIZE + 36 + dialectsBytes;
            int paddedCtxOffset = align8(rawCtxOffset);
            writeU32(body, paddedCtxOffset); // NegotiateContextOffset
            writeU16(body, 2); // NegotiateContextCount
            writeU16(body, 0); // Reserved2
            for (int d : dialects) writeU16(body, d);
            int pad = paddedCtxOffset - rawCtxOffset;
            for (int i = 0; i < pad; i++) body.write(0);
            body.write(ctx1);
            int padBetween = align8(ctx1.length) - ctx1.length;
            for (int i = 0; i < padBetween; i++) body.write(0);
            body.write(ctx2);

            byte[] req = buildPacket(CMD_NEGOTIATE, 0, 0, 0L, 1, 31, body.toByteArray());
            updatePreauthHash(req);
            byte[] resp = sendAndReceiveRaw(req, false, false, null, 0, 0);
            int status = getU32(resp, 8);
            if (status != STATUS_SUCCESS) {
                throw new SmbException(classifyNtStatus(status), status,
                        "SMB2 NEGOTIATE failed (0x" + Integer.toHexString(status) + ")");
            }
            if (resp.length < SMB2_HEADER_SIZE + 64) {
                throw new SmbException(ErrorKind.PROTOCOL, status, "Truncated SMB2 NEGOTIATE response");
            }
            int selectedDialect = getU16(resp, SMB2_HEADER_SIZE + 4);
            if (!isSupportedDialect(selectedDialect)) {
                throw new SmbException(ErrorKind.PROTOCOL, status,
                        "Unsupported SMB dialect returned (0x" + Integer.toHexString(selectedDialect) + ")");
            }
            dialect = selectedDialect;
            int secMode = getU16(resp, SMB2_HEADER_SIZE + 2);
            serverSigningRequired = (secMode & SEC_SIGNING_REQUIRED) != 0;
            serverCapabilities = getU32(resp, SMB2_HEADER_SIZE + 24);
            maxTransactSize = clampChunk(getU32(resp, SMB2_HEADER_SIZE + 28));
            maxReadSize = clampChunk(getU32(resp, SMB2_HEADER_SIZE + 32));
            if (dialect == DIALECT_311) {
                updatePreauthHash(resp);
                int ctxCount = getU16(resp, SMB2_HEADER_SIZE + 6);
                int ctxOff = getU32(resp, SMB2_HEADER_SIZE + 60);
                parseServerNegotiateContexts(resp, ctxOff, ctxCount);
                if (!preauthContextVerified) {
                    throw new SmbException(ErrorKind.PROTOCOL, status,
                            "SMB 3.1.1 server missing valid SHA-512 preauth integrity context");
                }
            }
        }

        private void parseServerNegotiateContexts(byte[] resp, int offset, int count) throws SmbException {
            if (count <= 0 || offset < SMB2_HEADER_SIZE + 64 || offset > resp.length) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "Invalid SMB 3.1.1 negotiate context offset");
            }
            int pos = offset;
            for (int i = 0; i < count; i++) {
                if (!validRange(resp.length, pos, 8)) {
                    throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated SMB 3.1.1 negotiate context header");
                }
                int type = getU16(resp, pos);
                int len = getU16(resp, pos + 2);
                int dataStart = pos + 8;
                if (!validRange(resp.length, dataStart, len)) {
                    throw new SmbException(ErrorKind.PROTOCOL, 0, "SMB 3.1.1 negotiate context length out of bounds");
                }
                if (type == CTX_PREAUTH_INTEGRITY) {
                    if (len < 6) {
                        throw new SmbException(ErrorKind.PROTOCOL, 0, "Malformed SMB 3.1.1 preauth context");
                    }
                    int algCount = getU16(resp, dataStart);
                    int saltLen = getU16(resp, dataStart + 2);
                    if (algCount < 1 || algCount > 16 || !validRange(len, 4, algCount * 2 + saltLen)) {
                        throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated SMB 3.1.1 preauth context payload");
                    }
                    int algId = getU16(resp, dataStart + 4);
                    if (algCount == 1 && algId == HASH_ALG_SHA512) {
                        preauthContextVerified = true;
                    }
                } else if (type == CTX_ENCRYPTION_CAPABILITIES && len >= 4) {
                    int cipherCount = getU16(resp, dataStart);
                    if (cipherCount >= 1) {
                        selectedCipher = getU16(resp, dataStart + 2);
                    }
                }
                int nextPos = dataStart + len;
                if (i + 1 < count) {
                    int aligned = align8(nextPos);
                    if (aligned < nextPos || aligned > resp.length) {
                        throw new SmbException(ErrorKind.PROTOCOL, 0, "Invalid negotiate context alignment");
                    }
                    pos = aligned;
                } else {
                    pos = nextPos;
                }
            }
        }

        private static int clampChunk(int serverValue) {
            if (serverValue <= 0) return MIN_READ_CHUNK_BYTES;
            return Math.max(MIN_READ_CHUNK_BYTES, Math.min(serverValue, MAX_READ_CHUNK_BYTES));
        }

        ProbeInfo probeNegotiateAndChallenge() throws IOException {
            negotiate();
            byte[] type1 = NtlmAuth.buildType1Message();
            byte[] spnegoInit = NtlmAuth.wrapSpnegoInit(type1);
            byte[] body = buildSessionSetupBody(spnegoInit);
            byte[] req = buildPacket(CMD_SESSION_SETUP, 0, 0, 0L, 1, 16, body);
            byte[] resp = sendAndReceiveRaw(req, false, false, null, 0, 0);
            int status = getU32(resp, 8);
            String nbName = "";
            String dnsName = "";
            if ((status == STATUS_MORE_PROCESSING_REQUIRED || status == STATUS_SUCCESS)
                    && resp.length >= SMB2_HEADER_SIZE + 8) {
                int secOff = getU16(resp, SMB2_HEADER_SIZE + 4);
                int secLen = getU16(resp, SMB2_HEADER_SIZE + 6);
                if (secOff >= SMB2_HEADER_SIZE + 8 && validRange(resp.length, secOff, secLen) && secLen > 0) {
                    byte[] secBuf = Arrays.copyOfRange(resp, secOff, secOff + secLen);
                    byte[] ntlmType2 = NtlmAuth.extractNtlmFromSpnego(secBuf);
                    if (ntlmType2 != null) {
                        NtlmAuth.ChallengeInfo ch = NtlmAuth.parseType2Message(ntlmType2);
                        nbName = ch.nbComputerName;
                        dnsName = ch.dnsComputerName;
                    }
                }
            }
            return new ProbeInfo(dialect, nbName, dnsName);
        }

        void authenticate(String domain, String username, String password, boolean guestMode) throws IOException {
            boolean anonymous = guestMode || username == null || username.trim().isEmpty();
            String user = anonymous ? "" : username.trim();
            String dom = anonymous ? "" : (domain == null ? "" : domain.trim());
            String pass = anonymous ? "" : (password == null ? "" : password);

            byte[] type1 = NtlmAuth.buildType1Message();
            byte[] spnego1 = NtlmAuth.wrapSpnegoInit(type1);
            byte[] req1 = buildPacket(CMD_SESSION_SETUP, 0, 0, 0L, 1, 31, buildSessionSetupBody(spnego1));
            if (dialect == DIALECT_311) updatePreauthHash(req1);
            byte[] resp1 = sendAndReceiveRaw(req1, false, false, null, 0, 0);
            int status1 = getU32(resp1, 8);
            if (resp1.length < SMB2_HEADER_SIZE + 8) {
                throw new SmbException(ErrorKind.PROTOCOL, status1, "Truncated SMB2 SESSION_SETUP step 1 response");
            }
            sessionId = getU64(resp1, 40);
            if (status1 != STATUS_MORE_PROCESSING_REQUIRED) {
                if (status1 == STATUS_SUCCESS && anonymous) {
                    int sessionFlags1 = getU16(resp1, SMB2_HEADER_SIZE + 2);
                    if (serverSigningRequired) {
                        throw new SmbException(ErrorKind.AUTH, STATUS_ACCESS_DENIED,
                                "Server requires SMB signing which cannot be satisfied by Guest/Anonymous");
                    }
                    if ((sessionFlags1 & SESSION_FLAG_ENCRYPT_DATA) != 0) {
                        throw new SmbException(ErrorKind.UNSUPPORTED_ENCRYPTION, status1,
                                "Server requires session encryption which cannot be satisfied by Guest/Anonymous");
                    }
                    signingActive = false;
                    encryptSession = false;
                    authenticated = true;
                    return;
                }
                throw new SmbException(classifyNtStatus(status1), status1,
                        "SMB2 SESSION_SETUP step 1 failed (0x" + Integer.toHexString(status1) + ")");
            }
            if (dialect == DIALECT_311) updatePreauthHash(resp1);

            int secOff = getU16(resp1, SMB2_HEADER_SIZE + 4);
            int secLen = getU16(resp1, SMB2_HEADER_SIZE + 6);
            if (secOff < SMB2_HEADER_SIZE + 8 || !validRange(resp1.length, secOff, secLen) || secLen <= 0) {
                throw new SmbException(ErrorKind.PROTOCOL, status1, "Invalid NTLM challenge security buffer");
            }
            byte[] secBuf1 = Arrays.copyOfRange(resp1, secOff, secOff + secLen);
            byte[] type2 = NtlmAuth.extractNtlmFromSpnego(secBuf1);
            if (type2 == null) {
                throw new SmbException(ErrorKind.AUTH, status1, "Server did not offer NTLMSSP challenge");
            }

            NtlmAuth.AuthResult authResult = NtlmAuth.buildType3Message(type1, type2, dom, user, pass, anonymous);
            byte[] spnego3 = NtlmAuth.wrapSpnegoResponse(authResult.type3Message);
            byte[] req2 = buildPacket(CMD_SESSION_SETUP, 0, 0, sessionId, 1, 31, buildSessionSetupBody(spnego3));
            if (dialect == DIALECT_311) updatePreauthHash(req2);

            byte[] resp2 = sendAndReceiveRaw(req2, false, false, null, 0, 0);
            int status2 = getU32(resp2, 8);
            if (status2 != STATUS_SUCCESS) {
                throw new SmbException(classifyNtStatus(status2), status2,
                        "SMB2 authentication rejected (0x" + Integer.toHexString(status2) + ")");
            }
            if (resp2.length < SMB2_HEADER_SIZE + 8) {
                throw new SmbException(ErrorKind.PROTOCOL, status2, "Truncated SMB2 SESSION_SETUP step 2 response");
            }
            sessionId = getU64(resp2, 40);
            int sessionFlags = getU16(resp2, SMB2_HEADER_SIZE + 2);
            boolean serverGuestOrNull = (sessionFlags & (SESSION_FLAG_IS_GUEST | SESSION_FLAG_IS_NULL)) != 0;

            // Never allow an explicit username/password login to silently downgrade into Guest/Anonymous!
            if (!anonymous && serverGuestOrNull) {
                throw new SmbException(ErrorKind.AUTH, STATUS_LOGON_FAILURE,
                        "SMB server downgraded password authentication to Guest/Anonymous");
            }
            boolean isGuestOrNull = anonymous || serverGuestOrNull;
            if (isGuestOrNull && serverSigningRequired) {
                throw new SmbException(ErrorKind.AUTH, STATUS_ACCESS_DENIED,
                        "Server requires SMB signing which cannot be satisfied by Guest/Anonymous");
            }

            encryptSession = (sessionFlags & SESSION_FLAG_ENCRYPT_DATA) != 0;

            if (!isGuestOrNull) {
                if (authResult.exportedSessionKey == null || authResult.exportedSessionKey.length != 16) {
                    throw new SmbException(ErrorKind.AUTH, STATUS_LOGON_FAILURE,
                            "Missing exported NTLMv2 session key");
                }
                deriveSessionKeys(authResult.exportedSessionKey);
                signingActive = serverSigningRequired;

                // Verify signature on final authenticated SESSION_SETUP response (P0-01).
                int resp2Flags = getU32(resp2, 16);
                boolean resp2Signed = (resp2Flags & FLAG_SIGNED) != 0;
                if (serverSigningRequired && !resp2Signed) {
                    throw new SmbException(ErrorKind.AUTH, STATUS_ACCESS_DENIED,
                            "Missing mandatory signature on final SMB2 SESSION_SETUP response");
                }
                if (resp2Signed) {
                    verifyPacketSignature(resp2);
                }
            } else {
                signingActive = false;
            }

            if (encryptSession && (dialect != DIALECT_311 || encryptionKey == null || selectedCipher != CIPHER_AES_128_GCM)) {
                throw new SmbException(ErrorKind.UNSUPPORTED_ENCRYPTION, status2,
                        "Server requires unsupported SMB encryption cipher; enable SMB 3.1.1 AES-GCM or disable forced encryption");
            }
            authenticated = true;
        }

        private void deriveSessionKeys(byte[] sessionKey16) throws IOException {
            try {
                if (dialect == DIALECT_202 || dialect == DIALECT_210) {
                    signingKey = Arrays.copyOf(sessionKey16, 16);
                } else if (dialect == DIALECT_300 || dialect == DIALECT_302) {
                    signingKey = sp800108Kdf(sessionKey16,
                            "SMB2AESCMAC\0".getBytes(StandardCharsets.US_ASCII),
                            "SmbSign\0".getBytes(StandardCharsets.US_ASCII), 128);
                    // SMB 3.0/3.0.2 encryption uses AES-CCM which is intentionally not advertised/implemented.
                    encryptionKey = null;
                    decryptionKey = null;
                } else if (dialect == DIALECT_311) {
                    signingKey = sp800108Kdf(sessionKey16,
                            "SMBSigningKey\0".getBytes(StandardCharsets.US_ASCII),
                            preauthHash, 128);
                    encryptionKey = sp800108Kdf(sessionKey16,
                            "SMBC2SCipherKey\0".getBytes(StandardCharsets.US_ASCII),
                            preauthHash, 128);
                    decryptionKey = sp800108Kdf(sessionKey16,
                            "SMBS2CCipherKey\0".getBytes(StandardCharsets.US_ASCII),
                            preauthHash, 128);
                } else {
                    throw new SmbException(ErrorKind.PROTOCOL, 0, "Unsupported SMB dialect for key derivation");
                }
            } catch (GeneralSecurityException ex) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "Failed to derive SMB session keys", ex);
            }
        }

        private byte[] buildSessionSetupBody(byte[] secBlob) {
            ByteArrayOutputStream body = new ByteArrayOutputStream(25 + secBlob.length);
            writeU16(body, 25); // StructureSize
            body.write(0); // Flags
            body.write(SEC_SIGNING_ENABLED); // SecurityMode
            writeU32(body, 0); // Capabilities
            writeU32(body, 0); // Channel
            writeU16(body, SMB2_HEADER_SIZE + 24); // SecurityBufferOffset
            writeU16(body, secBlob.length); // SecurityBufferLength
            writeU64(body, 0L); // PreviousSessionId
            body.write(secBlob, 0, secBlob.length);
            return body.toByteArray();
        }

        TreeHandle treeConnect(String shareName) throws IOException {
            String safeShare = validateShareName(shareName);
            String unc = "\\\\" + host + "\\" + safeShare;
            byte[] pathBytes = unc.getBytes(StandardCharsets.UTF_16LE);
            ByteArrayOutputStream body = new ByteArrayOutputStream(8 + pathBytes.length);
            writeU16(body, 9); // StructureSize
            writeU16(body, 0); // Flags/Reserved
            writeU16(body, SMB2_HEADER_SIZE + 8); // PathOffset
            writeU16(body, pathBytes.length);
            body.write(pathBytes, 0, pathBytes.length);

            // Session-level encryption covers TREE_CONNECT; otherwise SMB 3.1.1 mandates signed TREE_CONNECT.
            boolean encryptTreeConnect = encryptSession;
            boolean forceSign = !encryptTreeConnect && dialect == DIALECT_311 && signingKey != null;
            byte[] resp = sendAndReceive(CMD_TREE_CONNECT, 0, 1, 16, body.toByteArray(),
                    encryptTreeConnect, forceSign, null, 0, 0);
            int status = getU32(resp, 8);
            if (status != STATUS_SUCCESS) {
                throw new SmbException(classifyNtStatus(status), status,
                        "SMB2 TREE_CONNECT failed (0x" + Integer.toHexString(status) + ")");
            }
            if (resp.length < SMB2_HEADER_SIZE + 16) {
                throw new SmbException(ErrorKind.PROTOCOL, status, "Truncated SMB2 TREE_CONNECT response");
            }
            int treeId = getU32(resp, 36);
            int shareFlags = getU32(resp, SMB2_HEADER_SIZE + 4);
            boolean enc = encryptSession || (shareFlags & SHAREFLAG_ENCRYPT_DATA) != 0;
            if (enc && (dialect != DIALECT_311 || encryptionKey == null || selectedCipher != CIPHER_AES_128_GCM)) {
                TreeHandle temp = new TreeHandle(safeShare, treeId, false);
                treeDisconnect(temp);
                throw new SmbException(ErrorKind.UNSUPPORTED_ENCRYPTION, status,
                        "Share requires unsupported SMB encryption cipher");
            }
            return new TreeHandle(safeShare, treeId, enc);
        }

        void treeDisconnect(TreeHandle tree) {
            if (tree == null || isClosed()) return;
            try {
                byte[] body = new byte[4];
                putU16(body, 0, 4);
                byte[] resp = sendAndReceive(CMD_TREE_DISCONNECT, tree.treeId, 1, 4, body, tree.encryptData);
                int status = getU32(resp, 8);
                if (status != STATUS_SUCCESS) {
                    close();
                }
            } catch (IOException ex) {
                close();
            }
        }

        List<ShareInfo> listShares() throws IOException {
            TreeHandle ipc = treeConnect("IPC$");
            FileHandle pipe = null;
            try {
                pipe = createRaw(ipc, "srvsvc",
                        FILE_READ_DATA | FILE_WRITE_DATA | SYNCHRONIZE,
                        FILE_SHARE_ALL, FILE_OPEN, 0);
                // DCE/RPC Bind to srvsvc v3.0
                byte[] bindPdu = buildSrvsvcBindPdu(1);
                byte[] bindResp = ioctlPipeTransceive(ipc, pipe, bindPdu);
                validateSrvsvcBindAck(bindResp, 1);

                // DCE/RPC NetrShareEnum Level 1 (opnum 15) with ERROR_MORE_DATA resume loop
                List<ShareInfo> allShares = new ArrayList<>();
                Set<String> seenNames = new HashSet<>();
                int callId = 2;
                int resumeHandle = 0;
                for (int pageIdx = 0; pageIdx < 8; pageIdx++) {
                    int reqCallId = callId++;
                    byte[] enumPdu = buildNetShareEnumRequestPdu(reqCallId, "\\\\" + host, resumeHandle);
                    byte[] firstFrag = ioctlPipeTransceive(ipc, pipe, enumPdu);
                    ByteArrayOutputStream stubOut = new ByteArrayOutputStream();
                    boolean lastFrag = appendRpcResponseStub(firstFrag, reqCallId, stubOut);
                    byte[] readBuf = new byte[65536];
                    int guard = 0;
                    while (!lastFrag && guard++ < 64) {
                        int n = readRaw(ipc, pipe, 0L, readBuf, 0, readBuf.length, null);
                        if (n <= 0) {
                            throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated srvsvc RPC multi-fragment stream");
                        }
                        lastFrag = appendRpcResponseStub(Arrays.copyOf(readBuf, n), reqCallId, stubOut);
                    }
                    if (!lastFrag) {
                        throw new SmbException(ErrorKind.PROTOCOL, 0, "srvsvc RPC response exceeded fragment limit");
                    }
                    ShareEnumPage page = parseNetShareEnumLevel1Page(stubOut.toByteArray());
                    for (ShareInfo s : page.shares) {
                        String key = s.name.toLowerCase(Locale.ROOT);
                        if (seenNames.add(key)) {
                            allShares.add(s);
                        }
                    }
                    if (!page.moreData) {
                        return allShares;
                    }
                    if (page.resumeHandle == 0 || page.resumeHandle == resumeHandle) {
                        throw new SmbException(ErrorKind.PROTOCOL, 0, "srvsvc ERROR_MORE_DATA without advancing resumeHandle");
                    }
                    resumeHandle = page.resumeHandle;
                }
                throw new SmbException(ErrorKind.PROTOCOL, 0, "srvsvc NetShareEnum exceeded max resume pages");
            } finally {
                if (pipe != null) closeFileQuietly(ipc, pipe);
                treeDisconnect(ipc);
            }
        }

        List<DirEntry> listDirectory(TreeHandle tree, String relativePath, int maxEntries) throws IOException {
            return listDirectoryResult(tree, relativePath, maxEntries).entries;
        }

        DirectoryListResult listDirectoryResult(TreeHandle tree, String relativePath, int maxEntries) throws IOException {
            String smbPath = toSafeSmbBackslashPath(relativePath);
            FileHandle dir = createRaw(tree, smbPath,
                    FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
                    FILE_SHARE_ALL, FILE_OPEN, FILE_DIRECTORY_FILE);
            List<DirEntry> result = new ArrayList<>();
            int cap = maxEntries > 0 ? maxEntries : 2000;
            boolean truncated = false;
            try {
                byte[] pattern = "*".getBytes(StandardCharsets.UTF_16LE);
                int maxAllowedByCredits = (dialect == DIALECT_202 || (serverCapabilities & CAP_LARGE_MTU) == 0)
                        ? MIN_READ_CHUNK_BYTES
                        : Math.max(1, credits) * MIN_READ_CHUNK_BYTES;
                int outLen = Math.min(Math.min(maxTransactSize, 65536), maxAllowedByCredits);
                boolean restart = true;
                while (true) {
                    ByteArrayOutputStream body = new ByteArrayOutputStream(32 + pattern.length);
                    writeU16(body, 33); // StructureSize
                    body.write(FILE_INFO_CLASS_DIRECTORY);
                    body.write(restart ? 0x01 : 0x00); // SMB2_RESTART_SCANS on first query only
                    restart = false;
                    writeU32(body, 0); // FileIndex
                    body.write(dir.fileId, 0, 16);
                    writeU16(body, SMB2_HEADER_SIZE + 32); // FileNameOffset
                    writeU16(body, pattern.length);
                    writeU32(body, outLen);
                    body.write(pattern, 0, pattern.length);

                    int creditCharge = creditChargeFor(outLen);
                    byte[] resp = sendAndReceive(CMD_QUERY_DIRECTORY, tree.treeId, creditCharge, Math.max(16, creditCharge),
                            body.toByteArray(), tree.encryptData);
                    int status = getU32(resp, 8);
                    if (status == STATUS_NO_MORE_FILES) break;
                    if (status != STATUS_SUCCESS) {
                        throw new SmbException(classifyNtStatus(status), status,
                                "SMB2 QUERY_DIRECTORY failed (0x" + Integer.toHexString(status) + ")");
                    }
                    if (resp.length < SMB2_HEADER_SIZE + 8 || getU16(resp, SMB2_HEADER_SIZE) != 9) {
                        throw new SmbException(ErrorKind.PROTOCOL, status, "Truncated SMB2 QUERY_DIRECTORY response");
                    }
                    int bufOff = getU16(resp, SMB2_HEADER_SIZE + 2);
                    int bufLen = getU32(resp, SMB2_HEADER_SIZE + 4);
                    if (bufLen <= 0 || bufOff < SMB2_HEADER_SIZE + 8 || !validRange(resp.length, bufOff, bufLen)) {
                        throw new SmbException(ErrorKind.PROTOCOL, status, "Invalid SMB2 QUERY_DIRECTORY buffer bounds");
                    }
                    boolean hitCap = parseFileDirectoryInfo(resp, bufOff, bufLen, result, cap);
                    if (hitCap) {
                        truncated = true;
                        break;
                    }
                }
                return new DirectoryListResult(result, truncated);
            } finally {
                closeFileQuietly(tree, dir);
            }
        }

        FileHandle openFileReadOnly(TreeHandle tree, String relativePath) throws IOException {
            String smbPath = toSafeSmbBackslashPath(relativePath);
            if (smbPath.isEmpty()) {
                throw new SmbException(ErrorKind.INVALID_PATH, 0, "Cannot open share root as file");
            }
            return createRaw(tree, smbPath,
                    FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
                    FILE_SHARE_ALL, FILE_OPEN, FILE_NON_DIRECTORY_FILE);
        }

        int readFile(TreeHandle tree, FileHandle file, long offset, byte[] dest, int destOffset, int length) throws IOException {
            return readFile(tree, file, offset, dest, destOffset, length, null);
        }

        int readFile(TreeHandle tree, FileHandle file, long offset, byte[] dest, int destOffset, int length,
                IntConsumer onWireProgress) throws IOException {
            if (length <= 0) return 0;
            if (offset < 0L) throw new SmbException(ErrorKind.INVALID_PATH, 0, "Negative SMB read offset");
            if (credits <= 0) {
                throw new SmbException(ErrorKind.TRANSIENT_SESSION, STATUS_INSUFFICIENT_RESOURCES,
                        "No SMB2 credits available for READ");
            }
            int reqLen = Math.min(Math.min(length, dest.length - destOffset), maxReadSize);
            if (dialect == DIALECT_202 || (serverCapabilities & CAP_LARGE_MTU) == 0) {
                reqLen = Math.min(reqLen, MIN_READ_CHUNK_BYTES);
            } else {
                long maxByCredits = (long) credits * MIN_READ_CHUNK_BYTES;
                reqLen = (int) Math.min(reqLen, Math.min(maxByCredits, MAX_READ_CHUNK_BYTES));
            }
            return readRaw(tree, file, offset, dest, destOffset, reqLen, onWireProgress);
        }

        private int readRaw(TreeHandle tree, FileHandle file, long offset, byte[] dest, int destOffset, int reqLen,
                IntConsumer onWireProgress) throws IOException {
            ByteArrayOutputStream body = new ByteArrayOutputStream(49);
            writeU16(body, 49); // StructureSize
            body.write(0); // Padding
            body.write(0); // Flags
            writeU32(body, reqLen);
            writeU64(body, offset);
            body.write(file.fileId, 0, 16);
            writeU32(body, 0); // MinimumCount
            writeU32(body, 0); // Channel
            writeU32(body, 0); // RemainingBytes
            writeU16(body, 0); // ReadChannelInfoOffset
            writeU16(body, 0); // ReadChannelInfoLength
            body.write(0); // 1-byte buffer placeholder

            int charge = creditChargeFor(reqLen);
            int headerSkip = (tree.encryptData ? TRANSFORM_HEADER_SIZE : 0) + SMB2_HEADER_SIZE + 16;
            byte[] resp = sendAndReceive(CMD_READ, tree.treeId, charge, Math.max(32, charge * 2),
                    body.toByteArray(), tree.encryptData, false, onWireProgress, headerSkip, reqLen);
            int status = getU32(resp, 8);
            if (status == STATUS_END_OF_FILE) return -1;
            if (status != STATUS_SUCCESS && status != STATUS_BUFFER_OVERFLOW) {
                throw new SmbException(classifyNtStatus(status), status,
                        "SMB2 READ failed (0x" + Integer.toHexString(status) + ")");
            }
            if (resp.length < SMB2_HEADER_SIZE + 16 || getU16(resp, SMB2_HEADER_SIZE) != 17) {
                throw new SmbException(ErrorKind.PROTOCOL, status, "Truncated SMB2 READ response");
            }
            int dataOff = resp[SMB2_HEADER_SIZE + 2] & 0xFF;
            int dataLen = getU32(resp, SMB2_HEADER_SIZE + 4);
            if (dataLen == 0) return -1;
            if (dataLen < 0 || dataLen > reqLen || dataOff < SMB2_HEADER_SIZE + 16 || !validRange(resp.length, dataOff, dataLen)) {
                throw new SmbException(ErrorKind.PROTOCOL, status, "Invalid SMB2 READ data bounds");
            }
            System.arraycopy(resp, dataOff, dest, destOffset, dataLen);
            return dataLen;
        }

        void closeFile(TreeHandle tree, FileHandle file) throws IOException {
            if (tree == null || file == null || isClosed()) return;
            ByteArrayOutputStream body = new ByteArrayOutputStream(24);
            writeU16(body, 24);
            writeU16(body, 0);
            writeU32(body, 0);
            body.write(file.fileId, 0, 16);
            byte[] resp = sendAndReceive(CMD_CLOSE, tree.treeId, 1, 8, body.toByteArray(), tree.encryptData);
            int status = getU32(resp, 8);
            if (status != STATUS_SUCCESS) {
                throw new SmbException(classifyNtStatus(status), status,
                        "SMB2 CLOSE failed (0x" + Integer.toHexString(status) + ")");
            }
        }

        void closeFileQuietly(TreeHandle tree, FileHandle file) {
            try {
                closeFile(tree, file);
            } catch (IOException ex) {
                close();
            }
        }

        private FileHandle createRaw(
                TreeHandle tree, String smbPath, int desiredAccess,
                int shareAccess, int disposition, int createOptions) throws IOException {
            byte[] nameBytes = smbPath.isEmpty() ? new byte[0] : smbPath.getBytes(StandardCharsets.UTF_16LE);
            ByteArrayOutputStream body = new ByteArrayOutputStream(64 + nameBytes.length);
            writeU16(body, 57); // StructureSize
            body.write(0); // SecurityFlags
            body.write(0); // RequestedOplockLevel = NONE
            writeU32(body, 2); // ImpersonationLevel = Impersonation
            writeU64(body, 0L); // SmbCreateFlags
            writeU64(body, 0L); // Reserved
            writeU32(body, desiredAccess);
            writeU32(body, 0); // FileAttributes
            writeU32(body, shareAccess);
            writeU32(body, disposition);
            writeU32(body, createOptions);
            writeU16(body, SMB2_HEADER_SIZE + 56); // NameOffset
            writeU16(body, nameBytes.length);
            writeU32(body, 0); // CreateContextsOffset
            writeU32(body, 0); // CreateContextsLength
            if (nameBytes.length == 0) {
                body.write(0); // Minimum 1-byte buffer per MS-SMB2 2.2.13
            } else {
                body.write(nameBytes, 0, nameBytes.length);
            }

            byte[] resp = sendAndReceive(CMD_CREATE, tree.treeId, 1, 16, body.toByteArray(), tree.encryptData);
            int status = getU32(resp, 8);
            if (status != STATUS_SUCCESS) {
                throw new SmbException(classifyNtStatus(status), status,
                        "SMB2 CREATE failed (0x" + Integer.toHexString(status) + ")");
            }
            if (resp.length < SMB2_HEADER_SIZE + 80) {
                throw new SmbException(ErrorKind.PROTOCOL, status, "Truncated SMB2 CREATE response");
            }
            long lastWriteFt = getU64(resp, SMB2_HEADER_SIZE + 24);
            long endOfFile = getU64(resp, SMB2_HEADER_SIZE + 48);
            if (endOfFile < 0L) {
                throw new SmbException(ErrorKind.PROTOCOL, status, "Negative SMB2 EndOfFile");
            }
            byte[] fileId = Arrays.copyOfRange(resp, SMB2_HEADER_SIZE + 64, SMB2_HEADER_SIZE + 80);
            return new FileHandle(fileId, endOfFile, filetimeToUtcMs(lastWriteFt));
        }

        private byte[] ioctlPipeTransceive(TreeHandle tree, FileHandle pipe, byte[] inData) throws IOException {
            int maxByCredits = (dialect == DIALECT_202 || (serverCapabilities & CAP_LARGE_MTU) == 0)
                    ? MIN_READ_CHUNK_BYTES : Math.max(1, credits) * MIN_READ_CHUNK_BYTES;
            int maxOut = Math.min(Math.min(maxTransactSize, 65536), maxByCredits);
            ByteArrayOutputStream body = new ByteArrayOutputStream(56 + inData.length);
            writeU16(body, 57); // StructureSize
            writeU16(body, 0); // Reserved
            writeU32(body, FSCTL_PIPE_TRANSCEIVE);
            body.write(pipe.fileId, 0, 16);
            writeU32(body, SMB2_HEADER_SIZE + 56); // InputOffset
            writeU32(body, inData.length); // InputCount
            writeU32(body, 0); // MaxInputResponse
            writeU32(body, 0); // OutputOffset
            writeU32(body, 0); // OutputCount
            writeU32(body, maxOut); // MaxOutputResponse
            writeU32(body, 0x00000001); // SMB2_0_IOCTL_IS_FSCTL
            writeU32(body, 0); // Reserved2
            body.write(inData, 0, inData.length);

            int charge = creditChargeFor(Math.max(inData.length, maxOut));
            byte[] resp = sendAndReceive(CMD_IOCTL, tree.treeId, charge, Math.max(16, charge),
                    body.toByteArray(), tree.encryptData);
            int status = getU32(resp, 8);
            if (status != STATUS_SUCCESS && status != STATUS_BUFFER_OVERFLOW) {
                throw new SmbException(classifyNtStatus(status), status,
                        "SMB2 IOCTL pipe transceive failed (0x" + Integer.toHexString(status) + ")");
            }
            if (resp.length < SMB2_HEADER_SIZE + 48 || getU16(resp, SMB2_HEADER_SIZE) != 49) {
                throw new SmbException(ErrorKind.PROTOCOL, status, "Truncated SMB2 IOCTL response");
            }
            int outOff = getU32(resp, SMB2_HEADER_SIZE + 32);
            int outLen = getU32(resp, SMB2_HEADER_SIZE + 36);
            if (outLen == 0) return new byte[0];
            if (outLen < 0 || outOff < SMB2_HEADER_SIZE + 48 || !validRange(resp.length, outOff, outLen)) {
                throw new SmbException(ErrorKind.PROTOCOL, status, "Invalid SMB2 IOCTL output bounds");
            }
            return Arrays.copyOfRange(resp, outOff, outOff + outLen);
        }

        private int creditChargeFor(int payloadBytes) {
            if (dialect == DIALECT_202 || (serverCapabilities & CAP_LARGE_MTU) == 0) return 1;
            int needed = Math.max(1, (payloadBytes + 65535) / 65536);
            return Math.min(needed, Math.max(1, credits));
        }

        private byte[] buildPacket(int command, int flags, int treeId, long sessId,
                int creditCharge, int creditRequest, byte[] body) {
            int wireCharge = dialect == DIALECT_202 ? 0 : Math.max(1, creditCharge);
            int msgStep = Math.max(1, wireCharge);
            long msgId = nextMessageId;
            nextMessageId += msgStep;
            byte[] pkt = new byte[SMB2_HEADER_SIZE + body.length];
            pkt[0] = (byte) 0xFE;
            pkt[1] = 'S';
            pkt[2] = 'M';
            pkt[3] = 'B';
            putU16(pkt, 4, SMB2_HEADER_SIZE);
            putU16(pkt, 6, wireCharge);
            putU32(pkt, 8, 0); // Status
            putU16(pkt, 12, command);
            putU16(pkt, 14, creditRequest);
            putU32(pkt, 16, flags);
            putU32(pkt, 20, 0); // NextCommand
            putU64(pkt, 24, msgId);
            putU32(pkt, 32, 0); // Reserved/PID
            putU32(pkt, 36, treeId);
            putU64(pkt, 40, sessId);
            System.arraycopy(body, 0, pkt, SMB2_HEADER_SIZE, body.length);
            return pkt;
        }

        private byte[] sendAndReceive(int command, int treeId, int creditCharge, int creditRequest,
                byte[] body, boolean encrypt) throws IOException {
            return sendAndReceive(command, treeId, creditCharge, creditRequest, body, encrypt, false, null, 0, 0);
        }

        private byte[] sendAndReceive(int command, int treeId, int creditCharge, int creditRequest,
                byte[] body, boolean encrypt, boolean forceSign,
                IntConsumer wirePayloadProgress, int headerSkipBytes, int maxProgressBytes) throws IOException {
            boolean shouldSign = !encrypt && (signingActive || forceSign) && signingKey != null;
            int flags = shouldSign ? FLAG_SIGNED : 0;
            byte[] pkt = buildPacket(command, flags, treeId, sessionId, creditCharge, creditRequest, body);
            if (shouldSign) {
                signPacket(pkt);
            }
            return sendAndReceiveRaw(pkt, encrypt, shouldSign, wirePayloadProgress, headerSkipBytes, maxProgressBytes);
        }

        private byte[] sendAndReceiveRaw(byte[] pkt, boolean expectEncrypted, boolean expectSigned,
                IntConsumer wirePayloadProgress, int headerSkipBytes, int maxProgressBytes) throws IOException {
            int wireCharge = getU16(pkt, 6);
            int creditCost = dialect == DIALECT_202 ? 1 : Math.max(1, wireCharge);
            if (credits < creditCost) {
                throw new SmbException(ErrorKind.TRANSIENT_SESSION, STATUS_INSUFFICIENT_RESOURCES,
                        "Insufficient SMB2 credits (have=" + credits + ", need=" + creditCost + ")");
            }
            credits -= creditCost;

            int expectedCmd = getU16(pkt, 12);
            long expectedMsgId = getU64(pkt, 24);
            int expectedTreeId = getU32(pkt, 36);
            long expectedSessionId = getU64(pkt, 40);

            byte[] wireOut = expectEncrypted ? encryptTransform(pkt) : pkt;
            writeNetBiosFrame(out, wireOut);

            boolean sawPending = false;
            long expectedAsyncId = 0L;
            for (int loop = 0; loop < 64; loop++) {
                byte[] wireIn = readNetBiosFrame(in, wirePayloadProgress, headerSkipBytes, maxProgressBytes);
                boolean wasEncrypted = isTransformPacket(wireIn);
                if (expectEncrypted && !wasEncrypted) {
                    throw new SmbException(ErrorKind.AUTH, STATUS_ACCESS_DENIED,
                            "Received unencrypted SMB2 packet on encrypted channel");
                }
                byte[] plain = wasEncrypted ? decryptTransform(wireIn) : wireIn;
                if (plain.length < SMB2_HEADER_SIZE
                        || plain[0] != (byte) 0xFE || plain[1] != 'S' || plain[2] != 'M' || plain[3] != 'B') {
                    throw new SmbException(ErrorKind.PROTOCOL, 0, "Invalid SMB2 response header");
                }
                int respCmd = getU16(plain, 12);
                int respFlags = getU32(plain, 16);
                long respMsgId = getU64(plain, 24);
                long respSessionId = getU64(plain, 40);
                int status = getU32(plain, 8);

                if ((respFlags & FLAG_SERVER_TO_REDIR) == 0) {
                    throw new SmbException(ErrorKind.PROTOCOL, status, "SMB2 response missing SERVER_TO_REDIR flag");
                }
                if (respMsgId != expectedMsgId) {
                    continue;
                }
                if (respCmd != expectedCmd) {
                    throw new SmbException(ErrorKind.PROTOCOL, status, "SMB2 response command mismatch");
                }
                if (expectedSessionId != 0L && respSessionId != expectedSessionId) {
                    throw new SmbException(ErrorKind.AUTH, STATUS_ACCESS_DENIED, "SMB2 response SessionId mismatch");
                }

                // MS-SMB2 2.2.1.1: Async headers carry 64-bit AsyncId at [32..39] instead of Reserved+TreeId.
                boolean isAsync = (respFlags & FLAG_ASYNC_COMMAND) != 0;
                boolean isPending = isAsync && status == STATUS_PENDING;
                if (isAsync) {
                    long respAsyncId = getU64(plain, 32);
                    if (isPending) {
                        if (!sawPending) {
                            expectedAsyncId = respAsyncId;
                            sawPending = true;
                        } else if (respAsyncId != expectedAsyncId) {
                            throw new SmbException(ErrorKind.PROTOCOL, status, "SMB2 async pending AsyncId mismatch");
                        }
                    } else if (sawPending && respAsyncId != expectedAsyncId) {
                        throw new SmbException(ErrorKind.PROTOCOL, status, "SMB2 async completion AsyncId mismatch");
                    }
                } else {
                    int respTreeId = getU32(plain, 36);
                    if (expectedTreeId != 0 && respTreeId != expectedTreeId) {
                        throw new SmbException(ErrorKind.PROTOCOL, status, "SMB2 response TreeId mismatch");
                    }
                }

                // Enforce response signature protection BEFORE granting credits or returning payload (P0-01).
                if (!wasEncrypted) {
                    boolean signedFlag = (respFlags & FLAG_SIGNED) != 0;
                    if (expectSigned && !isPending) {
                        if (!signedFlag) {
                            throw new SmbException(ErrorKind.AUTH, STATUS_ACCESS_DENIED,
                                    "Missing mandatory SMB2 signature on response");
                        }
                        verifyPacketSignature(plain);
                    } else if (signedFlag && signingKey != null && authenticated) {
                        verifyPacketSignature(plain);
                    }
                }

                int granted = getU16(plain, 14);
                if (granted > 0) credits = Math.min(512, credits + granted);

                if (isPending) {
                    continue;
                }
                return plain;
            }
            throw new SmbException(ErrorKind.TRANSIENT_SESSION, STATUS_IO_TIMEOUT,
                    "Exceeded SMB2 async pending limit");
        }

        private void signPacket(byte[] pkt) throws IOException {
            if (signingKey == null) return;
            Arrays.fill(pkt, 48, 64, (byte) 0);
            try {
                byte[] sig = computeSignature(pkt);
                System.arraycopy(sig, 0, pkt, 48, 16);
            } catch (GeneralSecurityException ex) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "SMB signing failed", ex);
            }
        }

        private void verifyPacketSignature(byte[] pkt) throws IOException {
            if (signingKey == null) {
                throw new SmbException(ErrorKind.AUTH, STATUS_ACCESS_DENIED, "Missing SMB signing key");
            }
            byte[] received = Arrays.copyOfRange(pkt, 48, 64);
            byte[] copy = Arrays.copyOf(pkt, pkt.length);
            Arrays.fill(copy, 48, 64, (byte) 0);
            try {
                byte[] expected = computeSignature(copy);
                if (!constantTimeEquals(received, expected)) {
                    throw new SmbException(ErrorKind.AUTH, STATUS_ACCESS_DENIED,
                            "SMB2 response signature verification failed");
                }
            } catch (GeneralSecurityException ex) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "SMB signature check failed", ex);
            }
        }

        private byte[] computeSignature(byte[] pktWithZeroSig) throws GeneralSecurityException {
            if (dialect == DIALECT_202 || dialect == DIALECT_210) {
                Mac hmac = Mac.getInstance("HmacSHA256");
                hmac.init(new SecretKeySpec(signingKey, "HmacSHA256"));
                return Arrays.copyOf(hmac.doFinal(pktWithZeroSig), 16);
            }
            return aes128Cmac(signingKey, pktWithZeroSig);
        }

        private byte[] encryptTransform(byte[] plain) throws IOException {
            if (dialect != DIALECT_311 || encryptionKey == null || selectedCipher != CIPHER_AES_128_GCM) {
                throw new SmbException(ErrorKind.UNSUPPORTED_ENCRYPTION, 0, "SMB3 AES-GCM key unavailable");
            }
            try {
                byte[] nonce12 = new byte[12];
                RNG.nextBytes(nonce12);
                byte[] header = new byte[TRANSFORM_HEADER_SIZE];
                header[0] = (byte) 0xFD;
                header[1] = 'S';
                header[2] = 'M';
                header[3] = 'B';
                System.arraycopy(nonce12, 0, header, 20, 12);
                putU32(header, 36, plain.length);
                putU16(header, 40, 0); // Reserved
                putU16(header, 42, 0x0001); // Flags/EncryptionAlgorithm = Encrypted
                putU64(header, 44, sessionId);

                Cipher gcm = Cipher.getInstance("AES/GCM/NoPadding");
                gcm.init(Cipher.ENCRYPT_MODE, new SecretKeySpec(encryptionKey, "AES"), new GCMParameterSpec(128, nonce12));
                gcm.updateAAD(header, 20, 32);
                byte[] ctAndTag = gcm.doFinal(plain);
                int ctLen = ctAndTag.length - 16;
                System.arraycopy(ctAndTag, ctLen, header, 4, 16); // Signature = GCM tag

                byte[] outPkt = new byte[TRANSFORM_HEADER_SIZE + ctLen];
                System.arraycopy(header, 0, outPkt, 0, TRANSFORM_HEADER_SIZE);
                System.arraycopy(ctAndTag, 0, outPkt, TRANSFORM_HEADER_SIZE, ctLen);
                return outPkt;
            } catch (GeneralSecurityException ex) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "SMB3 AES-GCM encryption failed", ex);
            }
        }

        private byte[] decryptTransform(byte[] wire) throws IOException {
            if (dialect != DIALECT_311 || decryptionKey == null || selectedCipher != CIPHER_AES_128_GCM) {
                throw new SmbException(ErrorKind.UNSUPPORTED_ENCRYPTION, 0, "SMB3 AES-GCM decryption key unavailable");
            }
            if (wire.length < TRANSFORM_HEADER_SIZE + SMB2_HEADER_SIZE) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated SMB3 transform packet");
            }
            int cipherLen = wire.length - TRANSFORM_HEADER_SIZE;
            int origSize = getU32(wire, 36);
            if (origSize < SMB2_HEADER_SIZE || origSize != cipherLen) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "Invalid SMB3 transform payload size");
            }
            long respSess = getU64(wire, 44);
            if (sessionId != 0L && respSess != sessionId) {
                throw new SmbException(ErrorKind.AUTH, STATUS_ACCESS_DENIED, "SMB3 transform SessionId mismatch");
            }
            try {
                byte[] nonce12 = Arrays.copyOfRange(wire, 20, 32);
                byte[] ctAndTag = new byte[origSize + 16];
                System.arraycopy(wire, TRANSFORM_HEADER_SIZE, ctAndTag, 0, origSize);
                System.arraycopy(wire, 4, ctAndTag, origSize, 16); // GCM tag from header Signature

                Cipher gcm = Cipher.getInstance("AES/GCM/NoPadding");
                gcm.init(Cipher.DECRYPT_MODE, new SecretKeySpec(decryptionKey, "AES"), new GCMParameterSpec(128, nonce12));
                gcm.updateAAD(wire, 20, 32);
                return gcm.doFinal(ctAndTag);
            } catch (GeneralSecurityException ex) {
                throw new SmbException(ErrorKind.AUTH, STATUS_ACCESS_DENIED, "SMB3 AES-GCM decryption failed", ex);
            }
        }

        private static boolean isTransformPacket(byte[] pkt) {
            return pkt.length >= TRANSFORM_HEADER_SIZE
                    && pkt[0] == (byte) 0xFD && pkt[1] == 'S' && pkt[2] == 'M' && pkt[3] == 'B';
        }

        private void updatePreauthHash(byte[] message) throws IOException {
            try {
                MessageDigest md = MessageDigest.getInstance("SHA-512");
                md.update(preauthHash);
                md.update(message);
                preauthHash = md.digest();
            } catch (GeneralSecurityException ex) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "SHA-512 unavailable", ex);
            }
        }

        void logoffQuietly() {
            if (!authenticated || isClosed()) return;
            authenticated = false;
            try {
                byte[] body = new byte[4];
                putU16(body, 0, 4);
                sendAndReceive(CMD_LOGOFF, 0, 1, 1, body, encryptSession);
            } catch (IOException ignored) {
            }
        }

        @Override
        public void close() {
            closed = true;
            try { socket.close(); } catch (IOException ignored) {}
            if (signingKey != null) Arrays.fill(signingKey, (byte) 0);
            if (encryptionKey != null) Arrays.fill(encryptionKey, (byte) 0);
            if (decryptionKey != null) Arrays.fill(decryptionKey, (byte) 0);
        }
    }

    // --- Framing & binary helpers ---

    static void writeNetBiosFrame(OutputStream out, byte[] payload) throws IOException {
        int len = payload.length;
        if (len <= 0 || len > MAX_FRAME_BYTES) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Invalid SMB frame length: " + len);
        }
        byte[] header = new byte[] {
            0x00,
            (byte) ((len >>> 16) & 0xFF),
            (byte) ((len >>> 8) & 0xFF),
            (byte) (len & 0xFF)
        };
        out.write(header);
        out.write(payload);
        out.flush();
    }

    static byte[] readNetBiosFrame(DataInputStream in) throws IOException {
        return readNetBiosFrame(in, null, 0, 0);
    }

    /**
     * Reads one NetBIOS-framed SMB2/SMB3 packet in bounded slices, optionally reporting
     * live wire payload bytes as each TCP slice arrives so slow-drip streams keep
     * VodLoadControl's active-flow stall watchdog accurate without waiting for full frames.
     */
    static byte[] readNetBiosFrame(DataInputStream in, IntConsumer onPayloadProgress,
            int headerSkipBytes, int maxPayloadBytes) throws IOException {
        int b0 = in.read();
        if (b0 < 0) throw new EOFException("SMB server closed TCP connection");
        int b1 = in.readUnsignedByte();
        int b2 = in.readUnsignedByte();
        int b3 = in.readUnsignedByte();
        if (b0 != 0x00) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Unexpected NetBIOS frame type: " + b0);
        }
        int len = (b1 << 16) | (b2 << 8) | b3;
        if (len <= 0 || len > MAX_FRAME_BYTES) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Invalid SMB response frame length: " + len);
        }
        byte[] payload = new byte[len];
        int received = 0;
        int reportedPayload = 0;
        while (received < len) {
            int want = onPayloadProgress != null ? Math.min(WIRE_SLICE_BYTES, len - received) : (len - received);
            int n = in.read(payload, received, want);
            if (n < 0) throw new EOFException("Unexpected EOF inside SMB frame");
            received += n;
            if (onPayloadProgress != null && received > headerSkipBytes && reportedPayload < maxPayloadBytes) {
                int payloadSoFar = Math.min(maxPayloadBytes, received - headerSkipBytes);
                int delta = payloadSoFar - reportedPayload;
                if (delta > 0) {
                    reportedPayload = payloadSoFar;
                    onPayloadProgress.accept(delta);
                }
            }
        }
        return payload;
    }

    private static byte[] buildNegotiateContext(int type, byte[] data) {
        byte[] out = new byte[8 + data.length];
        putU16(out, 0, type);
        putU16(out, 2, data.length);
        putU32(out, 4, 0);
        System.arraycopy(data, 0, out, 8, data.length);
        return out;
    }

    static boolean parseFileDirectoryInfo(byte[] buf, int offset, int length, List<DirEntry> out, int cap)
            throws SmbException {
        if (buf == null || offset < 0 || length <= 0 || !validRange(buf.length, offset, length)) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Invalid FileDirectoryInformation slice");
        }
        int end = offset + length;
        int pos = offset;
        while (true) {
            if (!validRange(end, pos, 64)) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated FileDirectoryInformation entry");
            }
            int nextEntryOffset = getU32(buf, pos);
            long lastWriteFt = getU64(buf, pos + 24);
            long endOfFile = getU64(buf, pos + 40);
            int fileAttrs = getU32(buf, pos + 56);
            int nameLen = getU32(buf, pos + 60);
            if (nameLen < 0 || (nameLen & 1) != 0 || !validRange(end, pos + 64, nameLen)) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "Invalid FileDirectoryInformation filename length");
            }
            if (nameLen > 0) {
                String name = new String(buf, pos + 64, nameLen, StandardCharsets.UTF_16LE);
                if (!".".equals(name) && !"..".equals(name)) {
                    if (out.size() >= cap) {
                        return true; // Hit cap with more entries remaining -> truncated
                    }
                    boolean isDir = (fileAttrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                    out.add(new DirEntry(name, isDir, Math.max(0L, endOfFile), filetimeToUtcMs(lastWriteFt)));
                }
            }
            if (nextEntryOffset == 0) break;
            if (nextEntryOffset < 64 + nameLen || !validRange(end, pos, nextEntryOffset)) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "Invalid FileDirectoryInformation NextEntryOffset");
            }
            pos += nextEntryOffset;
        }
        return false;
    }

    static long filetimeToUtcMs(long filetime) {
        if (filetime <= FILETIME_EPOCH_DIFF_100NS) return 0L;
        return (filetime - FILETIME_EPOCH_DIFF_100NS) / 10_000L;
    }

    static long utcMsToFiletime(long utcMs) {
        return utcMs * 10_000L + FILETIME_EPOCH_DIFF_100NS;
    }

    private static int align8(int n) {
        return (n + 7) & ~7;
    }

    static int getU16(byte[] b, int off) {
        return (b[off] & 0xFF) | ((b[off + 1] & 0xFF) << 8);
    }

    static int getU32(byte[] b, int off) {
        return (b[off] & 0xFF)
                | ((b[off + 1] & 0xFF) << 8)
                | ((b[off + 2] & 0xFF) << 16)
                | ((b[off + 3] & 0xFF) << 24);
    }

    static long getU64(byte[] b, int off) {
        return (getU32(b, off) & 0xFFFFFFFFL) | ((getU32(b, off + 4) & 0xFFFFFFFFL) << 32);
    }

    static void putU16(byte[] b, int off, int v) {
        b[off] = (byte) (v & 0xFF);
        b[off + 1] = (byte) ((v >>> 8) & 0xFF);
    }

    static void putU32(byte[] b, int off, int v) {
        b[off] = (byte) (v & 0xFF);
        b[off + 1] = (byte) ((v >>> 8) & 0xFF);
        b[off + 2] = (byte) ((v >>> 16) & 0xFF);
        b[off + 3] = (byte) ((v >>> 24) & 0xFF);
    }

    static void putU64(byte[] b, int off, long v) {
        putU32(b, off, (int) (v & 0xFFFFFFFFL));
        putU32(b, off + 4, (int) ((v >>> 32) & 0xFFFFFFFFL));
    }

    static void writeU16(ByteArrayOutputStream out, int v) {
        out.write(v & 0xFF);
        out.write((v >>> 8) & 0xFF);
    }

    static void writeU32(ByteArrayOutputStream out, int v) {
        out.write(v & 0xFF);
        out.write((v >>> 8) & 0xFF);
        out.write((v >>> 16) & 0xFF);
        out.write((v >>> 24) & 0xFF);
    }

    static void writeU64(ByteArrayOutputStream out, long v) {
        writeU32(out, (int) (v & 0xFFFFFFFFL));
        writeU32(out, (int) ((v >>> 32) & 0xFFFFFFFFL));
    }

    private static boolean constantTimeEquals(byte[] a, byte[] b) {
        if (a == null || b == null || a.length != b.length) return false;
        int diff = 0;
        for (int i = 0; i < a.length; i++) diff |= (a[i] ^ b[i]);
        return diff == 0;
    }

    // --- DCE/RPC srvsvc NetShareEnumAll (Level 1, opnum 15) ---

    private static byte[] buildSrvsvcBindPdu(int callId) {
        ByteArrayOutputStream pdu = new ByteArrayOutputStream(72);
        pdu.write(5); // rpc_vers
        pdu.write(0); // rpc_vers_minor
        pdu.write(11); // PTYPE = bind
        pdu.write(0x03); // PFC_FIRST_FRAG | PFC_LAST_FRAG
        writeU32(pdu, 0x00000010); // Little-endian ASCII IEEE
        writeU16(pdu, 72); // frag_length
        writeU16(pdu, 0); // auth_length
        writeU32(pdu, callId);
        writeU16(pdu, 4280); // max_xmit_frag
        writeU16(pdu, 4280); // max_recv_frag
        writeU32(pdu, 0); // assoc_group_id
        pdu.write(1); // p_context_elem.n_context_elem
        pdu.write(0); pdu.write(0); pdu.write(0);
        writeU16(pdu, 0); // p_cont_id
        pdu.write(1); // n_transfer_syn
        pdu.write(0);
        // srvsvc UUID: 4b324fc8-1670-01d3-1278-5a47bf6ee188 v3.0
        writeUuidLe(pdu, 0x4b324fc8, 0x1670, 0x01d3, new byte[] {
            0x12, 0x78, 0x5a, 0x47, (byte) 0xbf, 0x6e, (byte) 0xe1, (byte) 0x88
        });
        writeU32(pdu, 3); // if_version 3.0
        // NDR transfer syntax: 8a885d04-1ceb-11c9-9fe8-08002b104860 v2.0
        writeUuidLe(pdu, 0x8a885d04, 0x1ceb, 0x11c9, new byte[] {
            (byte) 0x9f, (byte) 0xe8, 0x08, 0x00, 0x2b, 0x10, 0x48, 0x60
        });
        writeU32(pdu, 2); // version 2.0
        return pdu.toByteArray();
    }

    static void validateSrvsvcBindAck(byte[] bindResp) throws SmbException {
        validateSrvsvcBindAck(bindResp, -1);
    }

    static void validateSrvsvcBindAck(byte[] bindResp, int expectedCallId) throws SmbException {
        if (bindResp == null || bindResp.length < 28 || (bindResp[2] & 0xFF) != 12) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "srvsvc DCE/RPC Bind rejected");
        }
        int fragLen = getU16(bindResp, 8);
        if (fragLen < 28 || fragLen > bindResp.length) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated srvsvc DCE/RPC BindAck");
        }
        if (expectedCallId >= 0 && getU32(bindResp, 12) != expectedCallId) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "srvsvc DCE/RPC BindAck callId mismatch");
        }
        int secAddrLen = getU16(bindResp, 24);
        int resultListOff = (26 + secAddrLen + 3) & ~3;
        if (!validRange(fragLen, resultListOff, 8)) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Missing srvsvc DCE/RPC BindAck context result list");
        }
        int nResults = bindResp[resultListOff] & 0xFF;
        if (nResults < 1) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Empty srvsvc DCE/RPC BindAck result list");
        }
        int acceptResult = getU16(bindResp, resultListOff + 4);
        if (acceptResult != 0) {
            throw new SmbException(ErrorKind.PROTOCOL, 0,
                    "srvsvc DCE/RPC context rejected (result=" + acceptResult + ")");
        }
    }

    private static byte[] buildNetShareEnumRequestPdu(int callId, String uncServer, int resumeHandle) {
        ByteArrayOutputStream stub = new ByteArrayOutputStream(128);
        writeU32(stub, 0x00020000); // referent ID
        String s = uncServer + "\0";
        writeU32(stub, s.length()); // MaxCount
        writeU32(stub, 0); // Offset
        writeU32(stub, s.length()); // ActualCount
        byte[] sBytes = s.getBytes(StandardCharsets.UTF_16LE);
        stub.write(sBytes, 0, sBytes.length);
        while (stub.size() % 4 != 0) stub.write(0);

        writeU32(stub, 1); // Level
        writeU32(stub, 1); // SwitchValue
        writeU32(stub, 0x00020004); // Container referent ID
        writeU32(stub, 0); // EntriesRead
        writeU32(stub, 0); // Buffer NULL

        writeU32(stub, 0xFFFFFFFF); // PreferedMaximumLength
        writeU32(stub, 0x00020008); // ResumeHandle referent ID
        writeU32(stub, resumeHandle); // ResumeHandle value

        byte[] stubBytes = stub.toByteArray();
        int fragLen = 24 + stubBytes.length;
        ByteArrayOutputStream pdu = new ByteArrayOutputStream(fragLen);
        pdu.write(5);
        pdu.write(0);
        pdu.write(0); // PTYPE = request
        pdu.write(0x03); // FIRST | LAST
        writeU32(pdu, 0x00000010);
        writeU16(pdu, fragLen);
        writeU16(pdu, 0);
        writeU32(pdu, callId);
        writeU32(pdu, stubBytes.length); // alloc_hint
        writeU16(pdu, 0); // p_cont_id
        writeU16(pdu, 15); // opnum = NetrShareEnum
        pdu.write(stubBytes, 0, stubBytes.length);
        return pdu.toByteArray();
    }

    static boolean appendRpcResponseStub(byte[] pdu, ByteArrayOutputStream stubOut) throws SmbException {
        return appendRpcResponseStub(pdu, -1, stubOut);
    }

    static boolean appendRpcResponseStub(byte[] pdu, int expectedCallId, ByteArrayOutputStream stubOut) throws SmbException {
        if (pdu == null || pdu.length < 24 || (pdu[2] & 0xFF) != 2) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Unexpected srvsvc DCE/RPC response PDU");
        }
        int flags = pdu[3] & 0xFF;
        int fragLen = getU16(pdu, 8);
        int authLen = getU16(pdu, 10);
        if (fragLen < 24 || fragLen > pdu.length || authLen < 0 || authLen > fragLen - 24) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated srvsvc DCE/RPC response fragment");
        }
        if (expectedCallId >= 0 && getU32(pdu, 12) != expectedCallId) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "srvsvc DCE/RPC response callId mismatch");
        }
        int stubEnd = fragLen - authLen;
        if (stubEnd > 24) {
            stubOut.write(pdu, 24, stubEnd - 24);
        }
        return (flags & 0x02) != 0; // PFC_LAST_FRAG
    }

    static final class ShareEnumPage {
        final List<ShareInfo> shares;
        final int resumeHandle;
        final boolean moreData;

        ShareEnumPage(List<ShareInfo> shares, int resumeHandle, boolean moreData) {
            this.shares = shares;
            this.resumeHandle = resumeHandle;
            this.moreData = moreData;
        }
    }

    static List<ShareInfo> parseNetShareEnumLevel1Stub(byte[] stub) throws SmbException {
        return parseNetShareEnumLevel1Page(stub).shares;
    }

    static ShareEnumPage parseNetShareEnumLevel1Page(byte[] stub) throws SmbException {
        List<ShareInfo> shares = new ArrayList<>();
        if (stub == null || stub.length < 24) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated srvsvc NetrShareEnum stub");
        }
        int pos = 0;
        int level = getU32(stub, pos); pos += 4;
        int sw = getU32(stub, pos); pos += 4;
        if (level != 1 || sw != 1) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Unexpected srvsvc info level");
        }
        int containerRef = getU32(stub, pos); pos += 4;
        if (containerRef != 0) {
            if (!validRange(stub.length, pos, 8)) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated srvsvc container header");
            }
            int entriesRead = getU32(stub, pos); pos += 4;
            int arrayRef = getU32(stub, pos); pos += 4;
            if (entriesRead < 0 || entriesRead > 4096) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "Invalid srvsvc EntriesRead count");
            }
            if (entriesRead > 0 && arrayRef != 0) {
                if (!validRange(stub.length, pos, 4)) {
                    throw new SmbException(ErrorKind.PROTOCOL, 0, "Missing srvsvc array MaxCount");
                }
                int maxCount = getU32(stub, pos); pos += 4;
                if (maxCount < 0 || entriesRead > maxCount || entriesRead > (stub.length - pos) / 12) {
                    throw new SmbException(ErrorKind.PROTOCOL, 0, "srvsvc share array bounds overflow");
                }
                int[] nameRefs = new int[entriesRead];
                int[] types = new int[entriesRead];
                int[] remarkRefs = new int[entriesRead];
                for (int i = 0; i < entriesRead; i++) {
                    nameRefs[i] = getU32(stub, pos); pos += 4;
                    types[i] = getU32(stub, pos); pos += 4;
                    remarkRefs[i] = getU32(stub, pos); pos += 4;
                }
                for (int i = 0; i < entriesRead; i++) {
                    String name = "";
                    String remark = "";
                    if (nameRefs[i] != 0) {
                        int[] cursor = new int[] { pos };
                        name = readNdrUnicodeString(stub, cursor);
                        pos = cursor[0];
                    }
                    if (remarkRefs[i] != 0) {
                        int[] cursor = new int[] { pos };
                        remark = readNdrUnicodeString(stub, cursor);
                        pos = cursor[0];
                    }
                    if (!name.isEmpty()) {
                        shares.add(new ShareInfo(name, types[i], remark));
                    }
                }
            }
        }
        // Require complete trailing TotalEntries + ResumeHandle + Win32 return code.
        pos = (pos + 3) & ~3;
        if (!validRange(stub.length, pos, 8)) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated srvsvc NetShareEnum trailer");
        }
        pos += 4; // TotalEntries
        int resumeRef = getU32(stub, pos); pos += 4;
        int resumeHandle = 0;
        if (resumeRef != 0) {
            if (!validRange(stub.length, pos, 4)) {
                throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated srvsvc ResumeHandle value");
            }
            resumeHandle = getU32(stub, pos); pos += 4;
        }
        if (!validRange(stub.length, pos, 4)) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Missing srvsvc Win32 return status");
        }
        int win32Err = getU32(stub, pos);
        if (win32Err != 0 && win32Err != 234) { // 0=ERROR_SUCCESS, 234=ERROR_MORE_DATA
            ErrorKind kind = win32Err == 5 ? ErrorKind.ACCESS_DENIED : ErrorKind.PROTOCOL;
            throw new SmbException(kind, win32Err == 5 ? STATUS_ACCESS_DENIED : 0,
                    "srvsvc NetShareEnum failed (win32=" + win32Err + ")");
        }
        return new ShareEnumPage(shares, resumeHandle, win32Err == 234);
    }

    private static String readNdrUnicodeString(byte[] buf, int[] cursor) throws SmbException {
        int pos = (cursor[0] + 3) & ~3;
        if (!validRange(buf.length, pos, 12)) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "Truncated NDR unicode string header");
        }
        int maxCount = getU32(buf, pos);
        int offset = getU32(buf, pos + 4);
        int actualCount = getU32(buf, pos + 8);
        pos += 12;
        if (maxCount < 0 || offset < 0 || actualCount < 0
                || actualCount > maxCount || actualCount > (buf.length - pos) / 2) {
            throw new SmbException(ErrorKind.PROTOCOL, 0, "NDR unicode string bounds overflow");
        }
        String raw = new String(buf, pos, actualCount * 2, StandardCharsets.UTF_16LE);
        pos += actualCount * 2;
        pos = (pos + 3) & ~3;
        cursor[0] = Math.min(pos, buf.length);
        int nul = raw.indexOf('\0');
        return nul >= 0 ? raw.substring(0, nul) : raw;
    }

    private static void writeUuidLe(ByteArrayOutputStream out, int timeLow, int timeMid, int timeHi, byte[] node) {
        writeU32(out, timeLow);
        writeU16(out, timeMid);
        writeU16(out, timeHi);
        out.write(node, 0, node.length);
    }

    // --- Crypto: Pure-Java MD4, RC4, SP800-108 KDF, AES-128-CMAC ---

    static byte[] md4(byte[] input) {
        int msgLen = input.length;
        int padLen = ((56 - (msgLen + 1) % 64) + 64) % 64;
        byte[] padded = new byte[msgLen + 1 + padLen + 8];
        System.arraycopy(input, 0, padded, 0, msgLen);
        padded[msgLen] = (byte) 0x80;
        putU64(padded, padded.length - 8, (long) msgLen * 8L);

        int a = 0x67452301;
        int b = 0xEFCDAB89;
        int c = 0x98BADCFE;
        int d = 0x10325476;
        int[] x = new int[16];

        for (int off = 0; off < padded.length; off += 64) {
            for (int i = 0; i < 16; i++) x[i] = getU32(padded, off + i * 4);
            int aa = a, bb = b, cc = c, dd = d;

            for (int i = 0; i < 16; i += 4) {
                a = Integer.rotateLeft(a + ((b & c) | (~b & d)) + x[i], 3);
                d = Integer.rotateLeft(d + ((a & b) | (~a & c)) + x[i + 1], 7);
                c = Integer.rotateLeft(c + ((d & a) | (~d & b)) + x[i + 2], 11);
                b = Integer.rotateLeft(b + ((c & d) | (~c & a)) + x[i + 3], 19);
            }
            for (int i = 0; i < 4; i++) {
                a = Integer.rotateLeft(a + ((b & c) | (b & d) | (c & d)) + x[i] + 0x5A827999, 3);
                d = Integer.rotateLeft(d + ((a & b) | (a & c) | (b & c)) + x[i + 4] + 0x5A827999, 5);
                c = Integer.rotateLeft(c + ((d & a) | (d & b) | (a & b)) + x[i + 8] + 0x5A827999, 9);
                b = Integer.rotateLeft(b + ((c & d) | (c & a) | (d & a)) + x[i + 12] + 0x5A827999, 13);
            }
            int[] r3 = new int[] { 0, 2, 1, 3 };
            for (int idx : r3) {
                a = Integer.rotateLeft(a + (b ^ c ^ d) + x[idx] + 0x6ED9EBA1, 3);
                d = Integer.rotateLeft(d + (a ^ b ^ c) + x[idx + 8] + 0x6ED9EBA1, 9);
                c = Integer.rotateLeft(c + (d ^ a ^ b) + x[idx + 4] + 0x6ED9EBA1, 11);
                b = Integer.rotateLeft(b + (c ^ d ^ a) + x[idx + 12] + 0x6ED9EBA1, 15);
            }

            a += aa; b += bb; c += cc; d += dd;
        }
        byte[] digest = new byte[16];
        putU32(digest, 0, a);
        putU32(digest, 4, b);
        putU32(digest, 8, c);
        putU32(digest, 12, d);
        return digest;
    }

    static byte[] rc4(byte[] key, byte[] data) {
        byte[] s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte) i;
        int j = 0;
        for (int i = 0; i < 256; i++) {
            j = (j + (s[i] & 0xFF) + (key[i % key.length] & 0xFF)) & 0xFF;
            byte tmp = s[i]; s[i] = s[j]; s[j] = tmp;
        }
        byte[] out = new byte[data.length];
        int i = 0;
        j = 0;
        for (int k = 0; k < data.length; k++) {
            i = (i + 1) & 0xFF;
            j = (j + (s[i] & 0xFF)) & 0xFF;
            byte tmp = s[i]; s[i] = s[j]; s[j] = tmp;
            int idx = ((s[i] & 0xFF) + (s[j] & 0xFF)) & 0xFF;
            out[k] = (byte) (data[k] ^ s[idx]);
        }
        return out;
    }

    static byte[] sp800108Kdf(byte[] key, byte[] label, byte[] context, int outBits) throws GeneralSecurityException {
        int outBytes = outBits / 8;
        Mac hmac = Mac.getInstance("HmacSHA256");
        hmac.init(new SecretKeySpec(key, "HmacSHA256"));
        ByteArrayOutputStream result = new ByteArrayOutputStream(outBytes);
        int counter = 1;
        while (result.size() < outBytes) {
            hmac.reset();
            hmac.update(intToBe4(counter));
            hmac.update(label);
            hmac.update((byte) 0x00);
            hmac.update(context);
            hmac.update(intToBe4(outBits));
            byte[] block = hmac.doFinal();
            int take = Math.min(block.length, outBytes - result.size());
            result.write(block, 0, take);
            counter++;
        }
        return result.toByteArray();
    }

    private static byte[] intToBe4(int v) {
        return new byte[] {
            (byte) ((v >>> 24) & 0xFF),
            (byte) ((v >>> 16) & 0xFF),
            (byte) ((v >>> 8) & 0xFF),
            (byte) (v & 0xFF)
        };
    }

    static byte[] aes128Cmac(byte[] key16, byte[] message) throws GeneralSecurityException {
        Cipher aes = Cipher.getInstance("AES/ECB/NoPadding");
        aes.init(Cipher.ENCRYPT_MODE, new SecretKeySpec(key16, "AES"));
        byte[] zero = new byte[16];
        byte[] l = aes.doFinal(zero);
        byte[] k1 = cmacDouble(l);
        byte[] k2 = cmacDouble(k1);

        int n = (message.length + 15) / 16;
        boolean complete;
        if (n == 0) {
            n = 1;
            complete = false;
        } else {
            complete = (message.length % 16) == 0;
        }

        byte[] lastBlock = new byte[16];
        int lastStart = (n - 1) * 16;
        if (complete) {
            for (int i = 0; i < 16; i++) {
                lastBlock[i] = (byte) (message[lastStart + i] ^ k1[i]);
            }
        } else {
            int rem = message.length - lastStart;
            if (rem > 0) System.arraycopy(message, lastStart, lastBlock, 0, rem);
            lastBlock[rem] = (byte) 0x80;
            for (int i = 0; i < 16; i++) {
                lastBlock[i] ^= k2[i];
            }
        }

        byte[] x = new byte[16];
        byte[] y = new byte[16];
        for (int b = 0; b < n - 1; b++) {
            int off = b * 16;
            for (int i = 0; i < 16; i++) y[i] = (byte) (x[i] ^ message[off + i]);
            x = aes.doFinal(y);
        }
        for (int i = 0; i < 16; i++) y[i] = (byte) (x[i] ^ lastBlock[i]);
        return aes.doFinal(y);
    }

    private static byte[] cmacDouble(byte[] block) {
        byte[] out = new byte[16];
        int carry = 0;
        for (int i = 15; i >= 0; i--) {
            int v = (block[i] & 0xFF) << 1;
            out[i] = (byte) ((v & 0xFF) | carry);
            carry = (v >>> 8) & 1;
        }
        if ((block[0] & 0x80) != 0) {
            out[15] ^= (byte) 0x87;
        }
        return out;
    }

    // --- SPNEGO + NTLMv2 (MS-NLMP) ---

    static final class NtlmAuth {
        private static final byte[] NTLMSSP_SIG = new byte[] { 'N', 'T', 'L', 'M', 'S', 'S', 'P', 0 };
        private static final byte[] OID_SPNEGO = new byte[] { 0x06, 0x06, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x02 };
        private static final byte[] OID_NTLMSSP = new byte[] {
            0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, (byte) 0x82, 0x37, 0x02, 0x02, 0x0A
        };

        private static final int NTLMSSP_NEGOTIATE_UNICODE = 0x00000001;
        private static final int NTLMSSP_REQUEST_TARGET = 0x00000004;
        private static final int NTLMSSP_NEGOTIATE_SIGN = 0x00000010;
        private static final int NTLMSSP_NEGOTIATE_NTLM = 0x00000200;
        private static final int NTLMSSP_NEGOTIATE_ANONYMOUS = 0x00000800;
        private static final int NTLMSSP_NEGOTIATE_ALWAYS_SIGN = 0x00008000;
        private static final int NTLMSSP_NEGOTIATE_EXTENDED_SESSIONSECURITY = 0x00080000;
        private static final int NTLMSSP_NEGOTIATE_TARGET_INFO = 0x00800000;
        private static final int NTLMSSP_NEGOTIATE_VERSION = 0x02000000;
        private static final int NTLMSSP_NEGOTIATE_128 = 0x20000000;
        private static final int NTLMSSP_NEGOTIATE_KEY_EXCH = 0x40000000;
        private static final int NTLMSSP_NEGOTIATE_56 = 0x80000000;

        static final class ChallengeInfo {
            final byte[] serverChallenge;
            final int flags;
            final byte[] targetInfo;
            final long serverTimestamp;
            final boolean hasTimestamp;
            final String nbComputerName;
            final String dnsComputerName;

            ChallengeInfo(byte[] serverChallenge, int flags, byte[] targetInfo,
                    long serverTimestamp, boolean hasTimestamp, String nbComputerName, String dnsComputerName) {
                this.serverChallenge = serverChallenge;
                this.flags = flags;
                this.targetInfo = targetInfo;
                this.serverTimestamp = serverTimestamp;
                this.hasTimestamp = hasTimestamp;
                this.nbComputerName = nbComputerName;
                this.dnsComputerName = dnsComputerName;
            }
        }

        static final class AuthResult {
            final byte[] type3Message;
            final byte[] exportedSessionKey;
            AuthResult(byte[] type3Message, byte[] exportedSessionKey) {
                this.type3Message = type3Message;
                this.exportedSessionKey = exportedSessionKey;
            }
        }

        static byte[] buildType1Message() {
            int flags = NTLMSSP_NEGOTIATE_UNICODE
                    | NTLMSSP_REQUEST_TARGET
                    | NTLMSSP_NEGOTIATE_SIGN
                    | NTLMSSP_NEGOTIATE_NTLM
                    | NTLMSSP_NEGOTIATE_ALWAYS_SIGN
                    | NTLMSSP_NEGOTIATE_EXTENDED_SESSIONSECURITY
                    | NTLMSSP_NEGOTIATE_TARGET_INFO
                    | NTLMSSP_NEGOTIATE_VERSION
                    | NTLMSSP_NEGOTIATE_128
                    | NTLMSSP_NEGOTIATE_KEY_EXCH
                    | NTLMSSP_NEGOTIATE_56;
            byte[] msg = new byte[40];
            System.arraycopy(NTLMSSP_SIG, 0, msg, 0, 8);
            putU32(msg, 8, 1); // Type 1
            putU32(msg, 12, flags);
            // Version 6.1.7601 NTLMRevisionCurrent=15 (matching NTLMSSP_NEGOTIATE_VERSION)
            msg[32] = 6; msg[33] = 1;
            putU16(msg, 34, 7601);
            msg[39] = 15;
            return msg;
        }

        static ChallengeInfo parseType2Message(byte[] type2) throws SmbException {
            if (type2 == null || type2.length < 32 || !startsWith(type2, 0, NTLMSSP_SIG) || getU32(type2, 8) != 2) {
                throw new SmbException(ErrorKind.AUTH, STATUS_LOGON_FAILURE, "Invalid NTLM Type 2 challenge");
            }
            int flags = getU32(type2, 20);
            byte[] serverChallenge = Arrays.copyOfRange(type2, 24, 32);
            byte[] targetInfo = new byte[0];
            if (type2.length >= 48) {
                int tiLen = getU16(type2, 40);
                int tiOff = getU32(type2, 44);
                if (tiLen > 0 && tiOff >= 32 && validRange(type2.length, tiOff, tiLen)) {
                    targetInfo = Arrays.copyOfRange(type2, tiOff, tiOff + tiLen);
                }
            }
            long timestamp = 0L;
            boolean hasTs = false;
            String nbName = "";
            String dnsName = "";
            int pos = 0;
            while (pos + 4 <= targetInfo.length) {
                int avId = getU16(targetInfo, pos);
                int avLen = getU16(targetInfo, pos + 2);
                pos += 4;
                if (avId == 0) break;
                if (!validRange(targetInfo.length, pos, avLen)) break;
                if (avId == 0x0001) {
                    nbName = new String(targetInfo, pos, avLen, StandardCharsets.UTF_16LE);
                } else if (avId == 0x0003) {
                    dnsName = new String(targetInfo, pos, avLen, StandardCharsets.UTF_16LE);
                } else if (avId == 0x0007 && avLen == 8) {
                    timestamp = getU64(targetInfo, pos);
                    hasTs = true;
                }
                pos += avLen;
            }
            return new ChallengeInfo(serverChallenge, flags, targetInfo, timestamp, hasTs, nbName, dnsName);
        }

        static AuthResult buildType3Message(
                byte[] type1, byte[] type2,
                String domain, String username, String password, boolean anonymous) throws IOException {
            ChallengeInfo ch = parseType2Message(type2);
            int baseFlags = NTLMSSP_NEGOTIATE_UNICODE | NTLMSSP_NEGOTIATE_NTLM
                    | NTLMSSP_NEGOTIATE_EXTENDED_SESSIONSECURITY | NTLMSSP_NEGOTIATE_TARGET_INFO;
            if (anonymous) {
                int flags = baseFlags | NTLMSSP_NEGOTIATE_ANONYMOUS;
                byte[] msg = assembleType3(flags, new byte[0], new byte[0],
                        new byte[0], new byte[0], new byte[0], new byte[0], false);
                return new AuthResult(msg, null);
            }

            boolean useKeyExch = (ch.flags & NTLMSSP_NEGOTIATE_KEY_EXCH) != 0;
            int flags = baseFlags
                    | (ch.flags & (NTLMSSP_NEGOTIATE_SIGN | NTLMSSP_NEGOTIATE_ALWAYS_SIGN
                    | NTLMSSP_NEGOTIATE_128 | NTLMSSP_NEGOTIATE_56))
                    | (useKeyExch ? NTLMSSP_NEGOTIATE_KEY_EXCH : 0);

            byte[] ntHash = md4(password.getBytes(StandardCharsets.UTF_16LE));
            byte[] responseKeyNt;
            byte[] ntProofStr;
            byte[] sessionBaseKey;
            byte[] clientBlob;
            byte[] exportedSessionKey;
            byte[] encryptedRandomSessionKey = new byte[0];

            try {
                String userUpperDom = username.toUpperCase(Locale.ROOT) + domain;
                responseKeyNt = hmacMd5(ntHash, userUpperDom.getBytes(StandardCharsets.UTF_16LE));

                long timestamp = ch.hasTimestamp ? ch.serverTimestamp : utcMsToFiletime(System.currentTimeMillis());
                byte[] clientChallenge = new byte[8];
                RNG.nextBytes(clientChallenge);
                byte[] avTargetInfo = ch.hasTimestamp ? appendOrUpdateMicAvFlag(ch.targetInfo) : ch.targetInfo;

                ByteArrayOutputStream blob = new ByteArrayOutputStream(32 + avTargetInfo.length + 4);
                blob.write(1); // RespType
                blob.write(1); // HiRespType
                writeU16(blob, 0);
                writeU32(blob, 0);
                writeU64(blob, timestamp);
                blob.write(clientChallenge, 0, 8);
                writeU32(blob, 0);
                blob.write(avTargetInfo, 0, avTargetInfo.length);
                writeU32(blob, 0);
                clientBlob = blob.toByteArray();

                ByteArrayOutputStream proofInput = new ByteArrayOutputStream(8 + clientBlob.length);
                proofInput.write(ch.serverChallenge, 0, 8);
                proofInput.write(clientBlob, 0, clientBlob.length);
                ntProofStr = hmacMd5(responseKeyNt, proofInput.toByteArray());
                sessionBaseKey = hmacMd5(responseKeyNt, ntProofStr);

                if (useKeyExch) {
                    exportedSessionKey = new byte[16];
                    RNG.nextBytes(exportedSessionKey);
                    encryptedRandomSessionKey = rc4(sessionBaseKey, exportedSessionKey);
                } else {
                    exportedSessionKey = sessionBaseKey;
                }
            } catch (GeneralSecurityException ex) {
                throw new SmbException(ErrorKind.AUTH, STATUS_LOGON_FAILURE, "NTLMv2 computation failed", ex);
            } finally {
                Arrays.fill(ntHash, (byte) 0);
            }

            byte[] ntResponse = new byte[16 + clientBlob.length];
            System.arraycopy(ntProofStr, 0, ntResponse, 0, 16);
            System.arraycopy(clientBlob, 0, ntResponse, 16, clientBlob.length);
            byte[] lmResponse = new byte[24];

            byte[] domBytes = domain.getBytes(StandardCharsets.UTF_16LE);
            byte[] userBytes = username.getBytes(StandardCharsets.UTF_16LE);
            byte[] wsBytes = "ABPLAYER".getBytes(StandardCharsets.UTF_16LE);

            boolean includeMic = ch.hasTimestamp;
            if (includeMic) flags |= NTLMSSP_NEGOTIATE_VERSION;
            byte[] type3 = assembleType3(flags, lmResponse, ntResponse,
                    domBytes, userBytes, wsBytes, encryptedRandomSessionKey, includeMic);
            if (includeMic) {
                try {
                    Mac micMac = Mac.getInstance("HmacMD5");
                    micMac.init(new SecretKeySpec(exportedSessionKey, "HmacMD5"));
                    micMac.update(type1);
                    micMac.update(type2);
                    micMac.update(type3);
                    byte[] mic = micMac.doFinal();
                    System.arraycopy(mic, 0, type3, 72, 16);
                } catch (GeneralSecurityException ex) {
                    throw new SmbException(ErrorKind.AUTH, STATUS_LOGON_FAILURE, "NTLMv2 MIC computation failed", ex);
                }
            }
            return new AuthResult(type3, exportedSessionKey);
        }

        private static byte[] assembleType3(
                int flags, byte[] lmResp, byte[] ntResp,
                byte[] domBytes, byte[] userBytes, byte[] wsBytes,
                byte[] encSessionKey, boolean includeVersionAndMic) {
            int headerLen = includeVersionAndMic ? 88 : 64;
            int total = headerLen + domBytes.length + userBytes.length + wsBytes.length
                    + lmResp.length + ntResp.length + encSessionKey.length;
            byte[] msg = new byte[total];
            System.arraycopy(NTLMSSP_SIG, 0, msg, 0, 8);
            putU32(msg, 8, 3); // Type 3

            int off = headerLen;
            int domOff = off; off += domBytes.length;
            int userOff = off; off += userBytes.length;
            int wsOff = off; off += wsBytes.length;
            int lmOff = off; off += lmResp.length;
            int ntOff = off; off += ntResp.length;
            int keyOff = off;

            putSecBuf(msg, 12, lmResp.length, lmOff);
            putSecBuf(msg, 20, ntResp.length, ntOff);
            putSecBuf(msg, 28, domBytes.length, domOff);
            putSecBuf(msg, 36, userBytes.length, userOff);
            putSecBuf(msg, 44, wsBytes.length, wsOff);
            putSecBuf(msg, 52, encSessionKey.length, keyOff);
            putU32(msg, 60, flags);
            if (includeVersionAndMic) {
                msg[64] = 6; msg[65] = 1;
                putU16(msg, 66, 7601);
                msg[71] = 15;
            }
            System.arraycopy(domBytes, 0, msg, domOff, domBytes.length);
            System.arraycopy(userBytes, 0, msg, userOff, userBytes.length);
            System.arraycopy(wsBytes, 0, msg, wsOff, wsBytes.length);
            System.arraycopy(lmResp, 0, msg, lmOff, lmResp.length);
            System.arraycopy(ntResp, 0, msg, ntOff, ntResp.length);
            System.arraycopy(encSessionKey, 0, msg, keyOff, encSessionKey.length);
            return msg;
        }

        private static byte[] appendOrUpdateMicAvFlag(byte[] targetInfo) {
            ByteArrayOutputStream out = new ByteArrayOutputStream(targetInfo.length + 12);
            boolean updatedFlags = false;
            int pos = 0;
            while (pos + 4 <= targetInfo.length) {
                int avId = getU16(targetInfo, pos);
                int avLen = getU16(targetInfo, pos + 2);
                pos += 4;
                if (avId == 0) break;
                if (!validRange(targetInfo.length, pos, avLen)) break;
                writeU16(out, avId);
                if (avId == 0x0006 && avLen == 4) {
                    writeU16(out, 4);
                    writeU32(out, getU32(targetInfo, pos) | 0x00000002);
                    updatedFlags = true;
                } else {
                    writeU16(out, avLen);
                    out.write(targetInfo, pos, avLen);
                }
                pos += avLen;
            }
            if (!updatedFlags) {
                writeU16(out, 0x0006);
                writeU16(out, 4);
                writeU32(out, 0x00000002);
            }
            writeU16(out, 0);
            writeU16(out, 0);
            return out.toByteArray();
        }

        private static void putSecBuf(byte[] dst, int off, int len, int dataOff) {
            putU16(dst, off, len);
            putU16(dst, off + 2, len);
            putU32(dst, off + 4, dataOff);
        }

        private static byte[] hmacMd5(byte[] key, byte[] data) throws GeneralSecurityException {
            Mac mac = Mac.getInstance("HmacMD5");
            mac.init(new SecretKeySpec(key, "HmacMD5"));
            return mac.doFinal(data);
        }

        static byte[] wrapSpnegoInit(byte[] ntlmType1) {
            byte[] mechTypesSeq = derWrap(0x30, OID_NTLMSSP);
            byte[] mechTypesTag = derWrap(0xA0, mechTypesSeq);
            byte[] mechTokenOctet = derWrap(0x04, ntlmType1);
            byte[] mechTokenTag = derWrap(0xA2, mechTokenOctet);
            byte[] negTokenInitSeq = derWrap(0x30, concat(mechTypesTag, mechTokenTag));
            byte[] negTokenInitTag = derWrap(0xA0, negTokenInitSeq);
            return derWrap(0x60, concat(OID_SPNEGO, negTokenInitTag));
        }

        static byte[] wrapSpnegoResponse(byte[] ntlmType3) {
            byte[] responseToken = derWrap(0xA2, derWrap(0x04, ntlmType3));
            byte[] negTokenRespSeq = derWrap(0x30, responseToken);
            return derWrap(0xA1, negTokenRespSeq);
        }

        static byte[] extractNtlmFromSpnego(byte[] blob) {
            if (blob == null || blob.length < 12) return null;
            if (startsWith(blob, 0, NTLMSSP_SIG)) return blob;
            for (int i = 0; i <= blob.length - NTLMSSP_SIG.length; i++) {
                if (startsWith(blob, i, NTLMSSP_SIG)) {
                    int len = blob.length - i;
                    if (i >= 2 && blob[i - 2] == 0x04 && (blob[i - 1] & 0x80) == 0) {
                        len = Math.min(len, blob[i - 1] & 0x7F);
                    } else if (i >= 3 && blob[i - 3] == 0x04 && (blob[i - 2] & 0xFF) == 0x81) {
                        len = Math.min(len, blob[i - 1] & 0xFF);
                    } else if (i >= 4 && blob[i - 4] == 0x04 && (blob[i - 3] & 0xFF) == 0x82) {
                        len = Math.min(len, ((blob[i - 2] & 0xFF) << 8) | (blob[i - 1] & 0xFF));
                    }
                    return Arrays.copyOfRange(blob, i, i + len);
                }
            }
            return null;
        }

        private static byte[] derWrap(int tag, byte[] content) {
            int len = content.length;
            ByteArrayOutputStream out = new ByteArrayOutputStream(len + 6);
            out.write(tag);
            if (len < 0x80) {
                out.write(len);
            } else if (len <= 0xFF) {
                out.write(0x81);
                out.write(len);
            } else if (len <= 0xFFFF) {
                out.write(0x82);
                out.write((len >>> 8) & 0xFF);
                out.write(len & 0xFF);
            } else {
                out.write(0x83);
                out.write((len >>> 16) & 0xFF);
                out.write((len >>> 8) & 0xFF);
                out.write(len & 0xFF);
            }
            out.write(content, 0, len);
            return out.toByteArray();
        }

        private static byte[] concat(byte[] a, byte[] b) {
            byte[] out = new byte[a.length + b.length];
            System.arraycopy(a, 0, out, 0, a.length);
            System.arraycopy(b, 0, out, a.length, b.length);
            return out;
        }

        private static boolean startsWith(byte[] src, int off, byte[] prefix) {
            if (off < 0 || off + prefix.length > src.length) return false;
            for (int i = 0; i < prefix.length; i++) {
                if (src[off + i] != prefix[i]) return false;
            }
            return true;
        }
    }
}
