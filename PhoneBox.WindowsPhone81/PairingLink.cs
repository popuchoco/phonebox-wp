using System;
using System.Collections.Generic;
using System.Globalization;

namespace PhoneBox.WindowsPhone81
{
    internal sealed class PairingLink
    {
        private string _code;

        private PairingLink(string pc, string fingerprint, int port, IList<string> hosts, string code)
        {
            Pc = pc;
            Fingerprint = fingerprint;
            Port = port;
            Hosts = hosts;
            _code = code;
        }

        public string Pc { get; private set; }
        public string Fingerprint { get; private set; }
        public int Port { get; private set; }
        public IList<string> Hosts { get; private set; }
        public string Code { get { return _code; } }
        public string CheckCode
        {
            get { return Fingerprint.Substring(0, 4).ToUpperInvariant() + " " + Fingerprint.Substring(4, 4).ToUpperInvariant(); }
        }

        public void ClearCode()
        {
            _code = null;
        }

        public static PairingLink Parse(string text)
        {
            if (String.IsNullOrWhiteSpace(text))
                throw new FormatException("配對連結為空白或超過長度限制。");
            text = text.Trim();
            if (text.Length > 4096)
                throw new FormatException("配對連結為空白或超過長度限制。");

            string payload;
            if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Uri uri;
                if (!Uri.TryCreate(text, UriKind.Absolute, out uri) ||
                    !String.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(uri.Host, "ersinkoc.github.io", StringComparison.OrdinalIgnoreCase) ||
                    uri.Port != 443 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
                    !String.Equals(uri.AbsolutePath, "/phonebox/pair/", StringComparison.Ordinal) ||
                    uri.Fragment.Length < 2)
                    throw new FormatException("只接受 PhoneBox 官方配對連結格式。");

                int hash = text.IndexOf('#');
                if (hash < 0 || text.IndexOf('#', hash + 1) >= 0)
                    throw new FormatException("配對連結片段格式錯誤。");
                payload = text.Substring(hash + 1);
            }
            else if (text.StartsWith("phonebox://pair?", StringComparison.OrdinalIgnoreCase))
            {
                if (text.IndexOf('#') >= 0)
                    throw new FormatException("配對連結片段格式錯誤。");
                payload = text.Substring("phonebox://pair?".Length);
            }
            else
            {
                throw new FormatException("不支援這種配對連結。");
            }

            Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.Ordinal);
            string rawHosts = null;
            string[] pairs = payload.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                int equal = pairs[i].IndexOf('=');
                if (equal <= 0)
                    throw new FormatException("配對連結欄位格式錯誤。");
                string key = Decode(pairs[i].Substring(0, equal));
                string rawValue = pairs[i].Substring(equal + 1);
                if (key.Length == 0)
                    throw new FormatException("配對連結欄位名稱為空白。");
                if (key == "h")
                {
                    if (rawHosts != null)
                        throw new FormatException("配對連結含有重複欄位。");
                    rawHosts = rawValue;
                }
                else
                {
                    string value = Decode(rawValue);
                    if (key == "v" || key == "pc" || key == "fp" || key == "port" || key == "c")
                    {
                        if (fields.ContainsKey(key))
                            throw new FormatException("配對連結含有重複欄位。");
                        fields.Add(key, value);
                    }
                }
                // Unknown fields are ignored for v1 forward compatibility.
            }

            string version, pc, fingerprint, portText, code;
            if (!fields.TryGetValue("v", out version) || version != "1" ||
                !fields.TryGetValue("pc", out pc) || !fields.TryGetValue("fp", out fingerprint) ||
                !fields.TryGetValue("port", out portText) || !fields.TryGetValue("c", out code) || rawHosts == null)
                throw new FormatException("配對連結缺少必要欄位。");

            if (pc.Length == 0 || pc.Length > 64 || HasControl(pc))
                throw new FormatException("電腦名稱格式錯誤。");
            if (fingerprint.Length != 64 || !IsHex(fingerprint))
                throw new FormatException("憑證指紋格式錯誤。");
            int port;
            if (!Int32.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                throw new FormatException("連接埠格式錯誤。");
            if (code.Length < 16 || code.Length > 64 || !IsCode(code))
                throw new FormatException("一次性配對碼格式錯誤。");

            string[] rawHostItems = rawHosts.Split(',');
            if (rawHostItems.Length < 1 || rawHostItems.Length > 8)
                throw new FormatException("配對連結中的電腦位址數量錯誤。");
            List<string> hosts = new List<string>();
            for (int i = 0; i < rawHostItems.Length; i++)
            {
                string host = Decode(rawHostItems[i]);
                if (!IsAllowedHost(host) || hosts.Contains(host))
                    throw new FormatException("配對連結含有不支援的電腦位址。");
                hosts.Add(host);
            }

            return new PairingLink(pc, fingerprint.ToLowerInvariant(), port, hosts, code);
        }

        private static string Decode(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] == '%')
                {
                    if (i + 2 >= value.Length || !IsHex(value[i + 1]) || !IsHex(value[i + 2]))
                        throw new FormatException("配對連結含有錯誤的百分比編碼。");
                    i += 2;
                }
            }
            return Uri.UnescapeDataString(value);
        }

        internal static bool IsAllowedHost(string host)
        {
            if (String.IsNullOrEmpty(host))
                return false;

            int[] octets = new int[4];
            int octetIndex = 0;
            int octetStart = 0;
            for (int i = 0; i <= host.Length; i++)
            {
                if (i < host.Length && host[i] != '.')
                    continue;
                if (octetIndex >= octets.Length)
                    return false;

                int length = i - octetStart;
                if (length < 1 || length > 3 || (length > 1 && host[octetStart] == '0'))
                    return false;

                int value = 0;
                for (int j = octetStart; j < i; j++)
                {
                    char digit = host[j];
                    if (digit < '0' || digit > '9')
                        return false;
                    value = (value * 10) + (digit - '0');
                }
                if (value > 255)
                    return false;

                octets[octetIndex++] = value;
                octetStart = i + 1;
            }

            if (octetIndex != octets.Length)
                return false;

            string canonical = octets[0].ToString(CultureInfo.InvariantCulture) + "." +
                octets[1].ToString(CultureInfo.InvariantCulture) + "." +
                octets[2].ToString(CultureInfo.InvariantCulture) + "." +
                octets[3].ToString(CultureInfo.InvariantCulture);
            if (!String.Equals(host, canonical, StringComparison.Ordinal))
                return false;

            return octets[0] == 10 ||
                (octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31) ||
                (octets[0] == 192 && octets[1] == 168) ||
                (octets[0] == 100 && octets[1] >= 64 && octets[1] <= 127);
        }

        private static bool IsCode(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                      (c >= '0' && c <= '9') || c == '_' || c == '-'))
                    return false;
            }
            return true;
        }

        private static bool IsHex(string value)
        {
            for (int i = 0; i < value.Length; i++)
                if (!IsHex(value[i])) return false;
            return true;
        }

        private static bool IsHex(char value)
        {
            return (value >= '0' && value <= '9') || (value >= 'a' && value <= 'f') || (value >= 'A' && value <= 'F');
        }

        private static bool HasControl(string value)
        {
            for (int i = 0; i < value.Length; i++)
                if (Char.IsControl(value[i])) return true;
            return false;
        }
    }
}
