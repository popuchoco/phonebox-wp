using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Certificates;
using Windows.Security.Cryptography.Core;
using Windows.Storage;
using Windows.Storage.Streams;

namespace PhoneBox.WindowsPhone81
{
    internal sealed class PhoneBoxClient
    {
        private const int ConnectTimeoutMs = 3000;
        private const int WriteTimeoutMs = 3000;
        private const int ReadTimeoutMs = 8000;
        private const int MaxHeaderBytes = 16 * 1024;
        private const int MaxBodyBytes = 256 * 1024;
        private const string DeviceModel = "Windows Phone 8.1";

        private readonly object _sessionGate = new object();
        private ClientSession _session;
        private long _pairEpoch;
        private readonly string _deviceId;

        public PhoneBoxClient()
        {
            _deviceId = PhoneBoxIdentity.GetDeviceId();
        }

        public bool IsPaired { get { return GetSessionSnapshot() != null; } }
        public string PcName
        {
            get
            {
                ClientSession session = GetSessionSnapshot();
                return session == null ? null : session.Pc;
            }
        }

        public async Task<PairResult> PairAsync(PairingLink link, CancellationToken cancellationToken)
        {
            // A new claim is a new trust decision. Never let an earlier token survive any outcome.
            long pairEpoch = BeginPair();
            try
            {
                for (int i = 0; i < link.Hosts.Count; i++)
                {
                    if (!IsPairAttemptCurrent(pairEpoch, cancellationToken))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return PairResult.Failed;
                    }
                    StreamSocket socket = new StreamSocket();
                    try
                    {
                        try
                        {
                            await ConnectPinnedAsync(socket, link.Hosts[i], link.Port, link.Fingerprint, cancellationToken);
                        }
                        catch (ConnectTimeoutException)
                        {
                            continue;
                        }
                        catch (TransientConnectException)
                        {
                            continue;
                        }
                        catch (PinMismatchException)
                        {
                            ClearPairAttempt(pairEpoch);
                            return PairResult.PinMismatch;
                        }
                        catch (CertificateValidationException)
                        {
                            ClearPairAttempt(pairEpoch);
                            return PairResult.CertificateValidationFailed;
                        }
                        catch (InvalidPairingDataException)
                        {
                            ClearPairAttempt(pairEpoch);
                            return PairResult.InvalidPairingData;
                        }

                        if (!IsPairAttemptCurrent(pairEpoch, cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            return PairResult.Failed;
                        }
                        // The one-time code is sent exactly once, and only after this socket's leaf certificate matches.
                        HttpReply reply = await SendRequestAsync(socket,
                            BuildClaimRequest(link, link.Hosts[i]), cancellationToken);
                        if (reply.Status == 403)
                        {
                            ClearPairAttempt(pairEpoch);
                            return PairResult.Refused;
                        }
                        if (reply.Status != 200)
                        {
                            ClearPairAttempt(pairEpoch);
                            return PairResult.Failed;
                        }

                        ClaimResponse claim;
                        try
                        {
                            claim = Deserialize<ClaimResponse>(reply.Body);
                            ValidateClaim(claim, link.Fingerprint);
                        }
                        catch
                        {
                            ClearPairAttempt(pairEpoch);
                            return PairResult.InvalidResponse;
                        }

                        ClientSession session = new ClientSession(link.Pc, link.Fingerprint, claim.Hosts,
                            claim.Port, claim.Token);
                        if (!TryCommitPair(pairEpoch, session, cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            return PairResult.Failed;
                        }
                        return PairResult.Paired;
                    }
                    catch (OperationCanceledException)
                    {
                        ClearPairAttempt(pairEpoch);
                        throw;
                    }
                    catch
                    {
                        // Never repeat a claim POST after it may have reached the agent.
                        ClearPairAttempt(pairEpoch);
                        return PairResult.Failed;
                    }
                    finally
                    {
                        socket.Dispose();
                    }
                }

                ClearPairAttempt(pairEpoch);
                return PairResult.Unreachable;
            }
            finally
            {
                link.ClearCode();
            }
        }

        public async Task<PcMetrics> ReadStateAsync(CancellationToken cancellationToken)
        {
            ClientSession session = GetSessionSnapshot();
            if (session == null)
                throw new InvalidOperationException("尚未配對。");

            Exception lastError = null;
            for (int i = 0; i < session.Hosts.Length; i++)
            {
                StreamSocket socket = new StreamSocket();
                try
                {
                    try
                    {
                        await ConnectPinnedAsync(socket, session.Hosts[i], session.Port, session.Fingerprint, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (ConnectTimeoutException ex)
                    {
                        lastError = ex;
                        continue;
                    }
                    catch (TransientConnectException ex)
                    {
                        lastError = ex;
                        continue;
                    }
                    catch (PinMismatchException)
                    {
                        ClearSessionIfCurrent(session);
                        throw;
                    }
                    catch
                    {
                        ClearSessionIfCurrent(session);
                        throw;
                    }

                    HttpReply reply;
                    try
                    {
                        // Construct the bearer-bearing HTTP bytes only after this exact socket is pinned.
                        byte[] request = BuildStateRequest(session, session.Hosts[i]);
                        reply = await SendRequestAsync(socket, request, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (WriteTimeoutException ex)
                    {
                        lastError = ex;
                        continue;
                    }
                    catch (ReadTimeoutException ex)
                    {
                        lastError = ex;
                        continue;
                    }
                    catch (EndOfStreamException ex)
                    {
                        lastError = ex;
                        continue;
                    }
                    catch (RequestTransportException ex)
                    {
                        lastError = ex;
                        continue;
                    }
                    catch (InvalidDataException)
                    {
                        ClearSessionIfCurrent(session);
                        throw;
                    }

                    if (reply.Status == 408 || reply.Status == 429 || reply.Status >= 500)
                    {
                        lastError = new IOException("桌機代理暫時無法處理狀態讀取。");
                        continue;
                    }
                    if (reply.Status != 200)
                    {
                        ClearSessionIfCurrent(session);
                        if (reply.Status == 401 || reply.Status == 403)
                            throw new InvalidDataException("桌機代理拒絕了目前的配對憑證。");
                        throw new InvalidDataException("桌機代理拒絕了狀態讀取。");
                    }

                    StateResponse state;
                    try
                    {
                        state = Deserialize<StateResponse>(reply.Body);
                        if (state == null || state.Pc == null)
                            throw new SerializationException("狀態資料缺少 pc 欄位。");
                    }
                    catch
                    {
                        ClearSessionIfCurrent(session);
                        throw new InvalidDataException("桌機代理回傳的狀態資料格式錯誤。");
                    }
                    return state.Pc;
                }
                catch (PinMismatchException)
                {
                    throw;
                }
                catch (InvalidDataException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    ClearSessionIfCurrent(session);
                    throw;
                }
                finally
                {
                    socket.Dispose();
                }
            }

            if (lastError != null) throw new IOException("無法連線至已配對的電腦。", lastError);
            throw new IOException("無法連線至已配對的電腦。");
        }

        public void Clear()
        {
            lock (_sessionGate)
            {
                unchecked { _pairEpoch++; }
                _session = null;
            }
        }

        private long BeginPair()
        {
            lock (_sessionGate)
            {
                unchecked { _pairEpoch++; }
                _session = null;
                return _pairEpoch;
            }
        }

        private ClientSession GetSessionSnapshot()
        {
            lock (_sessionGate) return _session;
        }

        private bool TryCommitPair(long pairEpoch, ClientSession session, CancellationToken cancellationToken)
        {
            lock (_sessionGate)
            {
                if (_pairEpoch != pairEpoch || cancellationToken.IsCancellationRequested)
                    return false;
                _session = session;
                return true;
            }
        }

        private bool IsPairAttemptCurrent(long pairEpoch, CancellationToken cancellationToken)
        {
            lock (_sessionGate)
                return _pairEpoch == pairEpoch && !cancellationToken.IsCancellationRequested;
        }

        private void ClearPairAttempt(long pairEpoch)
        {
            lock (_sessionGate)
            {
                if (_pairEpoch == pairEpoch)
                    _session = null;
            }
        }

        private void ClearSessionIfCurrent(ClientSession session)
        {
            lock (_sessionGate)
            {
                if (Object.ReferenceEquals(_session, session))
                {
                    unchecked { _pairEpoch++; }
                    _session = null;
                }
            }
        }

        private async Task ConnectPinnedAsync(StreamSocket socket, string host, int port, string expectedFingerprint,
            CancellationToken cancellationToken)
        {
            byte[] expected = ParseFingerprint(expectedFingerprint);
            socket.Control.IgnorableServerCertificateErrors.Add(ChainValidationResult.Untrusted);
            socket.Control.IgnorableServerCertificateErrors.Add(ChainValidationResult.InvalidName);
            socket.Control.IgnorableServerCertificateErrors.Add(ChainValidationResult.IncompleteChain);

            using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(ConnectTimeoutMs);
                try
                {
                    await socket.ConnectAsync(new HostName(host), port.ToString(CultureInfo.InvariantCulture),
                        SocketProtectionLevel.Tls12).AsTask(timeout.Token);
                }
                catch (OperationCanceledException ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        cancellationToken.ThrowIfCancellationRequested();
                    if (timeout.IsCancellationRequested)
                        throw new ConnectTimeoutException("連線逾時。", ex);
                    throw new TerminalConnectException("連線非預期地中止。", ex);
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        cancellationToken.ThrowIfCancellationRequested();

                    SocketErrorStatus status;
                    try
                    {
                        status = SocketError.GetStatus(ex.HResult);
                    }
                    catch (Exception mappingException)
                    {
                        throw new TerminalConnectException("無法判斷連線失敗原因。", mappingException);
                    }

                    switch (status)
                    {
                        case SocketErrorStatus.ConnectionTimedOut:
                        case SocketErrorStatus.HostNotFound:
                        case SocketErrorStatus.NonAuthoritativeHostNotFound:
                        case SocketErrorStatus.ConnectionRefused:
                        case SocketErrorStatus.NetworkIsUnreachable:
                        case SocketErrorStatus.UnreachableHost:
                        case SocketErrorStatus.NetworkIsDown:
                        case SocketErrorStatus.NetworkDroppedConnectionOnReset:
                        case SocketErrorStatus.SoftwareCausedConnectionAbort:
                        case SocketErrorStatus.ConnectionResetByPeer:
                        case SocketErrorStatus.HostIsDown:
                            throw new TransientConnectException("暫時無法連線到桌機代理。", ex);
                        case SocketErrorStatus.CertificateExpired:
                        case SocketErrorStatus.CertificateUntrustedRoot:
                        case SocketErrorStatus.CertificateCommonNameIsIncorrect:
                        case SocketErrorStatus.CertificateWrongUsage:
                        case SocketErrorStatus.CertificateRevoked:
                        case SocketErrorStatus.CertificateNoRevocationCheck:
                        case SocketErrorStatus.CertificateRevocationServerOffline:
                        case SocketErrorStatus.CertificateIsInvalid:
                            throw new CertificateValidationException("TLS 憑證驗證失敗。", ex);
                        default:
                            throw new TerminalConnectException("桌機代理連線失敗。", ex);
                    }
                }
            }

            try
            {
                IReadOnlyList<ChainValidationResult> errors = socket.Information.ServerCertificateErrors;
                for (int i = 0; i < errors.Count; i++)
                {
                    ChainValidationResult error = errors[i];
                    if (error != ChainValidationResult.Success &&
                        error != ChainValidationResult.Untrusted &&
                        error != ChainValidationResult.InvalidName &&
                        error != ChainValidationResult.IncompleteChain)
                        throw new CertificateValidationException("TLS 憑證驗證失敗。");
                }
            }
            catch (CertificateValidationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CertificateValidationException("無法檢查 TLS 憑證驗證結果。", ex);
            }

            byte[] actual;
            try
            {
                Certificate certificate = socket.Information.ServerCertificate;
                if (certificate == null)
                    throw new CertificateValidationException("TLS 連線未提供伺服器憑證。");

                IBuffer certificateBlob = certificate.GetCertificateBlob();
                if (certificateBlob == null)
                    throw new CertificateValidationException("無法讀取 TLS 伺服器憑證。");
                actual = Sha256(certificateBlob);
                if (actual == null || actual.Length != 32)
                    throw new CertificateValidationException("無法驗證 TLS 伺服器憑證。");
            }
            catch (CertificateValidationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CertificateValidationException("無法驗證 TLS 伺服器憑證。", ex);
            }

            if (!FixedTimeEquals(actual, expected))
                throw new PinMismatchException("伺服器憑證指紋不符。");
        }

        private static byte[] Sha256(IBuffer data)
        {
            HashAlgorithmProvider provider = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256);
            IBuffer digest = provider.HashData(data);
            byte[] result = new byte[(int)digest.Length];
            using (DataReader reader = DataReader.FromBuffer(digest))
                reader.ReadBytes(result);
            return result;
        }

        private static byte[] ParseFingerprint(string fingerprint)
        {
            if (fingerprint == null || fingerprint.Length != 64)
                throw new InvalidPairingDataException("憑證指紋長度錯誤。");
            byte[] result = new byte[32];
            for (int i = 0; i < result.Length; i++)
            {
                int high = HexValue(fingerprint[i * 2]);
                int low = HexValue(fingerprint[(i * 2) + 1]);
                if (high < 0 || low < 0)
                    throw new InvalidPairingDataException("憑證指紋格式錯誤。");
                result[i] = (byte)((high << 4) | low);
            }
            return result;
        }

        private static int HexValue(char value)
        {
            if (value >= '0' && value <= '9') return value - '0';
            if (value >= 'a' && value <= 'f') return value - 'a' + 10;
            if (value >= 'A' && value <= 'F') return value - 'A' + 10;
            return -1;
        }

        private static bool FixedTimeEquals(byte[] first, byte[] second)
        {
            if (first == null || second == null || first.Length != second.Length) return false;
            int difference = 0;
            for (int i = 0; i < first.Length; i++) difference |= first[i] ^ second[i];
            return difference == 0;
        }

        private byte[] BuildClaimRequest(PairingLink link, string host)
        {
            string body = "{\"code\":\"" + link.Code + "\"}";
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            string headers = "POST /api/pair/claim HTTP/1.1\r\n" +
                "Host: " + host + ":" + link.Port.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "Content-Type: application/json\r\n" +
                "Content-Length: " + bodyBytes.Length.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "X-PhoneBox-Model: " + DeviceModel + "\r\n" +
                "Connection: close\r\n" +
                "Accept: application/json\r\n\r\n";
            byte[] headerBytes = EncodeAsciiHeaders(headers);
            byte[] result = new byte[headerBytes.Length + bodyBytes.Length];
            System.Buffer.BlockCopy(headerBytes, 0, result, 0, headerBytes.Length);
            System.Buffer.BlockCopy(bodyBytes, 0, result, headerBytes.Length, bodyBytes.Length);
            return result;
        }

        private byte[] BuildStateRequest(ClientSession session, string host)
        {
            string headers = "GET /api/state HTTP/1.1\r\n" +
                "Host: " + host + ":" + session.Port.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "Authorization: Bearer " + session.Token + "\r\n" +
                "X-PhoneBox-Device: " + _deviceId + "\r\n" +
                "X-PhoneBox-Model: " + DeviceModel + "\r\n" +
                "Connection: close\r\n" +
                "Accept: application/json\r\n\r\n";
            return EncodeAsciiHeaders(headers);
        }

        private static byte[] EncodeAsciiHeaders(string headers)
        {
            if (headers == null || headers.Length > MaxHeaderBytes)
                throw new InvalidDataException("HTTP 標頭超過 16 KiB 限制。");

            byte[] bytes = new byte[headers.Length];
            for (int i = 0; i < headers.Length; i++)
            {
                char value = headers[i];
                if (value > 0x7f)
                    throw new InvalidDataException("HTTP 標頭必須是 ASCII。");
                bytes[i] = (byte)value;
            }
            return bytes;
        }

        private static async Task<HttpReply> SendRequestAsync(StreamSocket socket, byte[] request, CancellationToken cancellationToken)
        {
            using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(WriteTimeoutMs);
                try
                {
                    using (DataWriter writer = new DataWriter(socket.OutputStream))
                    {
                        writer.WriteBytes(request);
                        await writer.StoreAsync().AsTask(timeout.Token);
                        await writer.FlushAsync().AsTask(timeout.Token);
                        writer.DetachStream();
                    }
                }
                catch (OperationCanceledException ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        cancellationToken.ThrowIfCancellationRequested();
                    if (timeout.IsCancellationRequested)
                        throw new WriteTimeoutException("寫入桌機代理逾時。", ex);
                    throw new RequestTransportException("寫入桌機代理時連線中止。", ex);
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        cancellationToken.ThrowIfCancellationRequested();
                    if (timeout.IsCancellationRequested)
                        throw new WriteTimeoutException("寫入桌機代理逾時。", ex);
                    throw new RequestTransportException("無法寫入桌機代理。", ex);
                }
            }

            using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(ReadTimeoutMs);
                try
                {
                    using (SocketByteReader reader = new SocketByteReader(socket.InputStream))
                        return await ReadResponseAsync(reader, timeout.Token);
                }
                catch (OperationCanceledException ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        cancellationToken.ThrowIfCancellationRequested();
                    if (timeout.IsCancellationRequested)
                        throw new ReadTimeoutException("讀取桌機代理逾時。", ex);
                    throw new RequestTransportException("讀取桌機代理時連線中止。", ex);
                }
                catch (EndOfStreamException)
                {
                    throw;
                }
                catch (InvalidDataException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        cancellationToken.ThrowIfCancellationRequested();
                    if (timeout.IsCancellationRequested)
                        throw new ReadTimeoutException("讀取桌機代理逾時。", ex);
                    throw new RequestTransportException("無法讀取桌機代理。", ex);
                }
            }
        }

        private static async Task<HttpReply> ReadResponseAsync(SocketByteReader reader, CancellationToken cancellationToken)
        {
            int headerBytes = 0;
            string statusLine = await reader.ReadLineAsync(8192, cancellationToken);
            headerBytes += statusLine.Length + 2;
            if (headerBytes > MaxHeaderBytes)
                throw new InvalidDataException("HTTP 標頭超過大小限制。");

            if (statusLine.Length < 12 || !statusLine.StartsWith("HTTP/1.1 ", StringComparison.Ordinal) ||
                statusLine[9] < '0' || statusLine[9] > '9' ||
                statusLine[10] < '0' || statusLine[10] > '9' ||
                statusLine[11] < '0' || statusLine[11] > '9' ||
                (statusLine.Length > 12 && statusLine[12] != ' '))
                throw new InvalidDataException("HTTP 狀態列格式錯誤。");
            int status = ((statusLine[9] - '0') * 100) + ((statusLine[10] - '0') * 10) +
                (statusLine[11] - '0');
            if (status < 100 || status > 599)
                throw new InvalidDataException("HTTP 狀態碼超出範圍。");

            Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                string line = await reader.ReadLineAsync(8192, cancellationToken);
                headerBytes += line.Length + 2;
                if (headerBytes > MaxHeaderBytes)
                    throw new InvalidDataException("HTTP 標頭超過大小限制。");
                if (line.Length == 0) break;
                if (line[0] == ' ' || line[0] == '\t')
                    throw new InvalidDataException("不接受折疊式 HTTP 標頭。");
                int colon = line.IndexOf(':');
                if (colon <= 0) throw new InvalidDataException("HTTP 標頭格式錯誤。");
                string name = line.Substring(0, colon);
                string value = line.Substring(colon + 1).Trim();
                if (!IsHeaderName(name) || HasHeaderControl(value))
                    throw new InvalidDataException("HTTP 標頭無效。");

                string existing;
                if (headers.TryGetValue(name, out existing))
                {
                    if (IsCriticalSingleHeader(name))
                        throw new InvalidDataException("HTTP 關鍵標頭重複。");
                    if (String.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase))
                        headers[name] = existing + "," + value;
                    // Repeated unused fields, including Set-Cookie, are deliberately not joined or interpreted.
                    continue;
                }
                headers.Add(name, value);
            }

            string contentEncoding;
            if (headers.TryGetValue("Content-Encoding", out contentEncoding) &&
                !String.Equals(contentEncoding, "identity", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("不支援壓縮的 HTTP 回應。");

            string transferEncoding, lengthText, connection;
            bool hasTransfer = headers.TryGetValue("Transfer-Encoding", out transferEncoding);
            bool hasLength = headers.TryGetValue("Content-Length", out lengthText);
            headers.TryGetValue("Connection", out connection);
            if (hasTransfer && hasLength)
                throw new InvalidDataException("HTTP 回應同時指定長度與傳輸編碼。");

            byte[] body;
            if (hasTransfer)
            {
                if (!String.Equals(transferEncoding, "chunked", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("不支援的 HTTP 傳輸編碼。");
                body = await ReadChunkedBodyAsync(reader, cancellationToken);
            }
            else if (hasLength)
            {
                int length;
                if (!TryParseAsciiDecimal(lengthText, out length) || length > MaxBodyBytes)
                    throw new InvalidDataException("HTTP 回應長度超出限制。");
                body = await reader.ReadExactlyAsync(length, cancellationToken);
            }
            else
            {
                if (!HasConnectionClose(connection))
                    throw new InvalidDataException("HTTP 回應缺少明確的結束方式。");
                body = await reader.ReadToEndAsync(MaxBodyBytes, cancellationToken);
            }

            if (body.Length > MaxBodyBytes)
                throw new InvalidDataException("HTTP 回應本文大小錯誤。");

            string contentType;
            bool hasContentType = headers.TryGetValue("Content-Type", out contentType);
            string mediaType = null;
            if (hasContentType && !TryGetContentMediaType(contentType, out mediaType))
                throw new InvalidDataException("HTTP 內容類型格式錯誤。");
            if (status == 200)
            {
                if (body.Length == 0)
                    throw new InvalidDataException("HTTP 回應本文為空。");
                if (!hasContentType || !IsJsonMediaType(mediaType))
                    throw new InvalidDataException("HTTP 回應不是 JSON。");
            }
            return new HttpReply(status, body);
        }

        private static async Task<byte[]> ReadChunkedBodyAsync(SocketByteReader reader, CancellationToken cancellationToken)
        {
            using (MemoryStream body = new MemoryStream())
            {
                while (true)
                {
                    string sizeLine = await reader.ReadLineAsync(128, cancellationToken);
                    if (sizeLine.Length == 0 || sizeLine.IndexOf(';') >= 0)
                        throw new InvalidDataException("HTTP 區塊長度格式錯誤。");
                    int size;
                    if (!Int32.TryParse(sizeLine, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out size) || size < 0)
                        throw new InvalidDataException("HTTP 區塊長度格式錯誤。");
                    if (size == 0)
                    {
                        string trailer = await reader.ReadLineAsync(8192, cancellationToken);
                        if (trailer.Length != 0)
                            throw new InvalidDataException("不支援 HTTP 區塊尾標頭。");
                        return body.ToArray();
                    }
                    if (body.Length + size > MaxBodyBytes)
                        throw new InvalidDataException("HTTP 回應本文超過大小限制。");
                    byte[] chunk = await reader.ReadExactlyAsync(size, cancellationToken);
                    body.Write(chunk, 0, chunk.Length);
                    int carriageReturn = await reader.ReadByteAsync(cancellationToken);
                    if (carriageReturn < 0)
                        throw new EndOfStreamException("HTTP 區塊結尾提前結束。");
                    if (carriageReturn != 13)
                        throw new InvalidDataException("HTTP 區塊結尾格式錯誤。");
                    int lineFeed = await reader.ReadByteAsync(cancellationToken);
                    if (lineFeed < 0)
                        throw new EndOfStreamException("HTTP 區塊結尾提前結束。");
                    if (lineFeed != 10)
                        throw new InvalidDataException("HTTP 區塊結尾格式錯誤。");
                }
            }
        }

        private static bool IsCriticalSingleHeader(string name)
        {
            return String.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(name, "Content-Encoding", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryParseAsciiDecimal(string text, out int value)
        {
            value = 0;
            if (String.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c < '0' || c > '9') return false;
                int digit = c - '0';
                if (value > (Int32.MaxValue - digit) / 10) return false;
                value = (value * 10) + digit;
            }
            return true;
        }

        private static bool IsHeaderName(string name)
        {
            if (String.IsNullOrEmpty(name)) return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                      "!#$%&'*+-.^_`|~".IndexOf(c) >= 0)) return false;
            }
            return true;
        }

        private static bool HasHeaderControl(string value)
        {
            for (int i = 0; i < value.Length; i++)
                if ((value[i] < 32 && value[i] != '\t') || value[i] > 126) return true;
            return false;
        }

        private static bool TryGetContentMediaType(string contentType, out string mediaType)
        {
            mediaType = null;
            if (String.IsNullOrEmpty(contentType)) return false;
            string[] parts = contentType.Split(';');
            mediaType = parts[0].Trim();
            int slash = mediaType.IndexOf('/');
            if (slash <= 0 || slash != mediaType.LastIndexOf('/') || slash == mediaType.Length - 1 ||
                !IsHeaderName(mediaType.Substring(0, slash)) || !IsHeaderName(mediaType.Substring(slash + 1)))
                return false;

            for (int i = 1; i < parts.Length; i++)
            {
                string parameter = parts[i].Trim();
                int equals = parameter.IndexOf('=');
                if (equals <= 0 || equals == parameter.Length - 1 ||
                    !IsHeaderName(parameter.Substring(0, equals).Trim()))
                    return false;
                string parameterValue = parameter.Substring(equals + 1).Trim();
                if (parameterValue.Length == 0) return false;
                if (parameterValue[0] == '"')
                {
                    if (!IsValidQuotedHeaderValue(parameterValue)) return false;
                }
                else if (!IsHeaderName(parameterValue))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsValidQuotedHeaderValue(string value)
        {
            if (value.Length < 2 || value[0] != '"' || value[value.Length - 1] != '"') return false;
            for (int i = 1; i < value.Length - 1; i++)
            {
                if (value[i] == '"') return false;
                if (value[i] == '\\')
                {
                    i++;
                    if (i >= value.Length - 1) return false;
                }
            }
            return true;
        }

        private static bool IsJsonMediaType(string mediaType)
        {
            return String.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                (mediaType != null && mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase) &&
                 mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
        }

        private static bool HasConnectionClose(string connection)
        {
            if (connection == null) return false;
            string[] tokens = connection.Split(',');
            for (int i = 0; i < tokens.Length; i++)
                if (String.Equals(tokens[i].Trim(), "close", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static T Deserialize<T>(byte[] body)
        {
            DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(T));
            using (MemoryStream stream = new MemoryStream(body))
                return (T)serializer.ReadObject(stream);
        }

        private static void ValidateClaim(ClaimResponse claim, string expectedFingerprint)
        {
            if (claim == null || !claim.Enabled || String.IsNullOrEmpty(claim.Token) || claim.Token.Length > 512 ||
                !IsPrintableToken(claim.Token) || String.IsNullOrEmpty(claim.Fingerprint) ||
                !String.Equals(claim.Fingerprint, expectedFingerprint, StringComparison.OrdinalIgnoreCase) ||
                claim.Port < 1 || claim.Port > 65535 || claim.Hosts == null || claim.Hosts.Length < 1 || claim.Hosts.Length > 8)
                throw new SerializationException("配對回應欄位無效。");
            for (int i = 0; i < claim.Hosts.Length; i++)
                if (!PairingLink.IsAllowedHost(claim.Hosts[i])) throw new SerializationException("配對回應含有不支援的主機位址。");
        }

        private static bool IsPrintableToken(string token)
        {
            for (int i = 0; i < token.Length; i++)
                if (token[i] < 33 || token[i] > 126) return false;
            return true;
        }

        private sealed class HttpReply
        {
            public HttpReply(int status, byte[] body) { Status = status; Body = body; }
            public int Status { get; private set; }
            public byte[] Body { get; private set; }
        }

        private sealed class PinMismatchException : IOException
        {
            public PinMismatchException(string message) : base(message) { }
        }

        private sealed class CertificateValidationException : IOException
        {
            public CertificateValidationException(string message) : base(message) { }
            public CertificateValidationException(string message, Exception innerException) : base(message, innerException) { }
        }

        private sealed class InvalidPairingDataException : FormatException
        {
            public InvalidPairingDataException(string message) : base(message) { }
        }

        private sealed class ConnectTimeoutException : IOException
        {
            public ConnectTimeoutException(string message, Exception innerException) : base(message, innerException) { }
        }

        private sealed class TransientConnectException : IOException
        {
            public TransientConnectException(string message, Exception innerException) : base(message, innerException) { }
        }

        private sealed class TerminalConnectException : IOException
        {
            public TerminalConnectException(string message, Exception innerException) : base(message, innerException) { }
        }

        private sealed class WriteTimeoutException : IOException
        {
            public WriteTimeoutException(string message, Exception innerException) : base(message, innerException) { }
        }

        private sealed class ReadTimeoutException : IOException
        {
            public ReadTimeoutException(string message, Exception innerException) : base(message, innerException) { }
        }

        private sealed class RequestTransportException : IOException
        {
            public RequestTransportException(string message, Exception innerException) : base(message, innerException) { }
        }

        private sealed class ClientSession
        {
            public ClientSession(string pc, string fingerprint, string[] hosts, int port, string token)
            {
                Pc = pc;
                Fingerprint = fingerprint;
                Hosts = new string[hosts.Length];
                Array.Copy(hosts, Hosts, hosts.Length);
                Port = port;
                Token = token;
            }

            public readonly string Pc;
            public readonly string Fingerprint;
            public readonly string[] Hosts;
            public readonly int Port;
            public readonly string Token;
        }

        internal enum PairResult
        {
            Paired,
            Refused,
            PinMismatch,
            CertificateValidationFailed,
            InvalidPairingData,
            InvalidResponse,
            Unreachable,
            Failed
        }

        [DataContract]
        private sealed class ClaimResponse
        {
            [DataMember(Name = "enabled")] public bool Enabled { get; set; }
            [DataMember(Name = "pc")] public string Pc { get; set; }
            [DataMember(Name = "port")] public int Port { get; set; }
            [DataMember(Name = "token")] public string Token { get; set; }
            [DataMember(Name = "fingerprint")] public string Fingerprint { get; set; }
            [DataMember(Name = "hosts")] public string[] Hosts { get; set; }
            [DataMember(Name = "macs")] public string[] Macs { get; set; }
        }

        [DataContract]
        private sealed class StateResponse
        {
            [DataMember(Name = "pc")] public PcMetrics Pc { get; set; }
        }

        private static readonly string DeviceIdSetting = "PhoneBox.DeviceId";

        private static class PhoneBoxIdentity
        {
            public static string GetDeviceId()
            {
                var settings = ApplicationData.Current.LocalSettings.Values;
                object value;
                string id = settings.TryGetValue(DeviceIdSetting, out value) ? value as string : null;
                if (IsValidDeviceId(id)) return id;
                IBuffer randomBuffer = CryptographicBuffer.GenerateRandom(6);
                byte[] bytes;
                CryptographicBuffer.CopyToByteArray(randomBuffer, out bytes);
                id = BitConverter.ToString(bytes).Replace("-", String.Empty).ToLowerInvariant();
                settings[DeviceIdSetting] = id;
                return id;
            }

            private static bool IsValidDeviceId(string id)
            {
                if (id == null || id.Length != 12) return false;
                for (int i = 0; i < id.Length; i++)
                    if (!((id[i] >= '0' && id[i] <= '9') || (id[i] >= 'a' && id[i] <= 'f'))) return false;
                return true;
            }
        }
    }

    [DataContract]
    internal sealed class PcMetrics
    {
        [DataMember(Name = "cpu")] public double? Cpu { get; set; }
        [DataMember(Name = "cpuName")] public string CpuName { get; set; }
        [DataMember(Name = "ramUsedGb")] public double? RamUsedGb { get; set; }
        [DataMember(Name = "ramTotalGb")] public double? RamTotalGb { get; set; }
        [DataMember(Name = "gpu")] public GpuMetrics Gpu { get; set; }
        [DataMember(Name = "netDownBps")] public double? NetDownBps { get; set; }
        [DataMember(Name = "netUpBps")] public double? NetUpBps { get; set; }
    }

    [DataContract]
    internal sealed class GpuMetrics
    {
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "util")] public double? Util { get; set; }
        [DataMember(Name = "temp")] public double? Temp { get; set; }
    }

    internal static class PhoneBoxFormats
    {
        public static string Number(double? value, string suffix)
        {
            return value.HasValue && !Double.IsNaN(value.Value) && !Double.IsInfinity(value.Value)
                ? Math.Round(value.Value).ToString("0", CultureInfo.InvariantCulture) + suffix
                : "—";
        }

        public static string Memory(double? used, double? total)
        {
            if (!used.HasValue || !total.HasValue || used.Value < 0 || total.Value < 0 ||
                Double.IsNaN(used.Value) || Double.IsInfinity(used.Value) ||
                Double.IsNaN(total.Value) || Double.IsInfinity(total.Value)) return "—";
            return used.Value.ToString("0.0", CultureInfo.InvariantCulture) + " / " +
                total.Value.ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        }

        public static string Rate(double? bytesPerSecond)
        {
            if (!bytesPerSecond.HasValue || bytesPerSecond.Value < 0 || Double.IsNaN(bytesPerSecond.Value) ||
                Double.IsInfinity(bytesPerSecond.Value)) return "—";
            double value = bytesPerSecond.Value;
            if (value >= 1024 * 1024) return (value / (1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB/s";
            if (value >= 1024) return (value / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " KB/s";
            return value.ToString("0", CultureInfo.InvariantCulture) + " B/s";
        }
    }

    internal sealed class SocketByteReader : IDisposable
    {
        private readonly DataReader _reader;
        private byte[] _buffer = new byte[0];
        private int _offset;
        private bool _eof;

        public SocketByteReader(IInputStream stream)
        {
            _reader = new DataReader(stream);
            _reader.InputStreamOptions = InputStreamOptions.Partial;
        }

        public async Task<int> ReadByteAsync(CancellationToken cancellationToken)
        {
            if (_offset >= _buffer.Length && !await LoadBufferAsync(cancellationToken)) return -1;
            return _buffer[_offset++];
        }

        public async Task<string> ReadLineAsync(int maxBytes, CancellationToken cancellationToken)
        {
            StringBuilder line = new StringBuilder();
            while (true)
            {
                int value = await ReadByteAsync(cancellationToken);
                if (value < 0) throw new EndOfStreamException("HTTP 回應提前結束。");
                if (value == 13)
                {
                    int lineFeed = await ReadByteAsync(cancellationToken);
                    if (lineFeed < 0)
                        throw new EndOfStreamException("HTTP 行結尾提前結束。");
                    if (lineFeed != 10)
                        throw new InvalidDataException("HTTP 行結尾格式錯誤。");
                    return line.ToString();
                }
                if (value == 10 || value == 0 || value > 127)
                    throw new InvalidDataException("HTTP 行含有無效字元。");
                if (line.Length >= maxBytes)
                    throw new InvalidDataException("HTTP 行超過長度限制。");
                line.Append((char)value);
            }
        }

        public async Task<byte[]> ReadExactlyAsync(int length, CancellationToken cancellationToken)
        {
            byte[] result = new byte[length];
            int copied = 0;
            while (copied < length)
            {
                if (_offset >= _buffer.Length && !await LoadBufferAsync(cancellationToken))
                    throw new EndOfStreamException("HTTP 本文未完整傳送。");
                int count = Math.Min(length - copied, _buffer.Length - _offset);
                System.Buffer.BlockCopy(_buffer, _offset, result, copied, count);
                _offset += count;
                copied += count;
            }
            return result;
        }

        public async Task<byte[]> ReadToEndAsync(int maxLength, CancellationToken cancellationToken)
        {
            using (MemoryStream output = new MemoryStream())
            {
                while (true)
                {
                    if (_offset >= _buffer.Length && !await LoadBufferAsync(cancellationToken))
                        return output.ToArray();
                    int available = _buffer.Length - _offset;
                    if (output.Length + available > maxLength)
                        throw new InvalidDataException("HTTP 本文超過大小限制。");
                    output.Write(_buffer, _offset, available);
                    _offset += available;
                }
            }
        }

        private async Task<bool> LoadBufferAsync(CancellationToken cancellationToken)
        {
            if (_offset < _buffer.Length) return true;
            if (_eof) return false;
            uint loaded = await _reader.LoadAsync(4096).AsTask(cancellationToken);
            if (loaded == 0)
            {
                _eof = true;
                _buffer = new byte[0];
                _offset = 0;
                return false;
            }
            _buffer = new byte[(int)loaded];
            _reader.ReadBytes(_buffer);
            _offset = 0;
            return true;
        }

        public void Dispose()
        {
            _reader.DetachStream();
            _reader.Dispose();
        }
    }
}
