using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace LocalMusic
{
    internal sealed class TrackSearch
    {
        private readonly Field[] _fields;
        public char Initial { get { return _fields.Length == 0 ? '#' : _fields[0].Initial; } }

        public TrackSearch(params string[] text)
        {
            _fields = text.Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(value => new Field(value)).ToArray();
        }

        public bool Matches(string term)
        {
            return _fields.Any(field => field.Matches(term));
        }

        private sealed class Field
        {
            private static readonly Regex Words = new Regex("[a-zA-Z]+|[0-9]+");
            private static readonly Regex HanOnly = new Regex(@"^[\u3400-\u9fff\uf900-\ufaff]+$");
            private static readonly Dictionary<char, string> AlternateInitials = new Dictionary<char, string>
            {
                { '乐', "ly" }, { '樂', "ly" }, { '单', "dsc" }, { '單', "dsc" }, { '曾', "cz" },
                { '区', "qo" }, { '區', "qo" }, { '仇', "cq" }, { '解', "jx" }, { '查', "cz" },
                { '翟', "dz" }, { '重', "cz" }, { '行', "hx" }, { '长', "cz" }, { '長', "cz" },
                { '朝', "cz" }, { '藏', "cz" }, { '强', "qj" }, { '強', "qj" }, { '宿', "sx" },
                { '靓', "jl" }, { '靚', "jl" }, { '玟', "mw" }, { '沈', "cs" }, { '覃', "qt" }
            };
            private readonly string _text;
            private readonly string _initials;
            private readonly string _romanized;
            private readonly string[] _options;
            public char Initial
            {
                get
                {
                    if (_initials.Length == 0 || _initials[0] < 'a' || _initials[0] > 'z')
                        return '#';
                    return char.ToUpperInvariant(_initials[0]);
                }
            }

            public Field(string text)
            {
                _text = text;
                string romanized = WindowsPinyin.Transliterate(text.Replace("'", "").Replace("’", "")).ToLowerInvariant();
                string[] syllables = Words.Matches(romanized).Cast<Match>().Select(match => match.Value).ToArray();
                _romanized = string.Concat(syllables);
                _initials = string.Concat(syllables.Select(word => char.IsDigit(word[0]) ? word : word.Substring(0, 1)));
                if (syllables.Length == text.Length && HanOnly.IsMatch(text) && text.Any(AlternateInitials.ContainsKey))
                {
                    _options = new string[syllables.Length];
                    for (int i = 0; i < _options.Length; i++)
                    {
                        string variants;
                        AlternateInitials.TryGetValue(text[i], out variants);
                        _options[i] = syllables[i].Substring(0, 1) + variants;
                    }
                }
            }

            public bool Matches(string term)
            {
                if (Contains(_text, term) || Contains(_initials, term) || Contains(_romanized, term))
                    return true;
                if (_options == null)
                    return false;
                for (int start = 0; start <= _options.Length - term.Length; start++)
                {
                    int offset = 0;
                    while (offset < term.Length && _options[start + offset].IndexOf(char.ToLowerInvariant(term[offset])) >= 0)
                        offset++;
                    if (offset == term.Length)
                        return true;
                }
                return false;
            }

            private static bool Contains(string text, string term)
            {
                return text.IndexOf(term, StringComparison.CurrentCultureIgnoreCase) >= 0;
            }
        }
    }

    internal static class WindowsPinyin
    {
        private static readonly Lazy<TransformHandle> Transform = new Lazy<TransformHandle>(Open);
        private static readonly Regex Han = new Regex(@"[\u3400-\u9fff\uf900-\ufaff]|[\ud840-\ud88f][\udc00-\udfff]");

        public static string Transliterate(string text)
        {
            if (!Han.IsMatch(text))
                return text;
            var transform = Transform.Value;
            if (transform == null)
                return text;
            var buffer = new StringBuilder(text, text.Length * 9 + 32);
            int length = text.Length;
            int limit = length;
            int error = 0;
            lock (transform)
                TransliterateBuffer(transform, buffer, ref length, buffer.Capacity, 0, ref limit, ref error);
            return error <= 0 ? buffer.ToString() : text;
        }

        private static TransformHandle Open()
        {
            try
            {
                int error = 0;
                var transform = OpenTransform("Han-Latin; Latin-ASCII", -1, 0, null, 0, IntPtr.Zero, ref error);
                if (error <= 0 && transform != null && !transform.IsInvalid)
                    return transform;
                if (transform != null)
                    transform.Dispose();
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return null;
        }

        private sealed class TransformHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private TransformHandle() : base(true) { }
            protected override bool ReleaseHandle()
            {
                CloseTransform(handle);
                return true;
            }
        }

        [DllImport("icu.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "utrans_openU", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern TransformHandle OpenTransform(string id, int idLength, int direction, string rules,
            int rulesLength, IntPtr parseError, ref int error);

        [DllImport("icu.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "utrans_transUChars", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern void TransliterateBuffer(TransformHandle handle, [In, Out] StringBuilder text,
            ref int length, int capacity, int start, ref int limit, ref int error);

        [DllImport("icu.dll", ExactSpelling = true, EntryPoint = "utrans_close", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern void CloseTransform(IntPtr handle);
    }
}
