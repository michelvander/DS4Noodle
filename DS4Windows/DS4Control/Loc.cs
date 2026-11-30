/*
DS4Windows
Copyright (C) 2023  Travis Nickles

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;
using System.Globalization;

namespace DS4Windows
{
    /// <summary>
    /// A translatable text that is not resolved yet: resource key, English fallback
    /// (a composite format string) and its arguments. Arguments may themselves be
    /// LocText (resolved recursively). Lets IO-free code (calibration, Lab suggestions)
    /// say WHAT to show without depending on resources or the current language.
    /// </summary>
    public readonly struct LocText
    {
        private readonly string fallback;
        private readonly object[] args;

        public LocText(string key, string fallback, params object[] args)
        {
            Key = key;
            this.fallback = fallback;
            this.args = args;
        }

        public string Key { get; }
        public string Fallback => fallback ?? "";
        public object[] Args => args ?? Array.Empty<object>();

        public bool IsEmpty => string.IsNullOrEmpty(Key) && string.IsNullOrEmpty(Fallback);

        /// <summary>English text with invariant number formatting (tests, logs).</summary>
        public override string ToString()
        {
            if (Args.Length == 0) return Fallback;
            var resolved = new object[Args.Length];
            for (int i = 0; i < Args.Length; i++)
            {
                resolved[i] = Args[i] is LocText t ? t.ToString() : Args[i];
            }
            try
            {
                return string.Format(CultureInfo.InvariantCulture, Fallback, resolved);
            }
            catch (FormatException)
            {
                return Fallback;
            }
        }
    }

    /// <summary>
    /// Translation lookup for C# code. Reads Translations/Strings*.resx through the
    /// ResourceManager directly, so new keys work without regenerating Strings.Designer.cs
    /// (dotnet build/publish does not run the Visual Studio resx code generator).
    /// Never throws: a missing key or a broken translation falls back to the English text.
    /// </summary>
    public static class Loc
    {
        /// <summary>Text for <paramref name="key"/> in the current UI language, or the fallback.</summary>
        public static string Get(string key, string fallback = null)
        {
            if (!string.IsNullOrEmpty(key))
            {
                try
                {
                    string v = DS4WinWPF.Translations.Strings.ResourceManager.GetString(key, CultureInfo.CurrentUICulture);
                    if (!string.IsNullOrEmpty(v)) return v;
                }
                catch
                {
                    // missing satellite assembly or resource: use the fallback
                }
            }
            return fallback ?? key ?? "";
        }

        /// <summary>
        /// Translated composite format with the current culture (decimal comma in pt-BR).
        /// A translation whose placeholders do not match the arguments falls back to English.
        /// </summary>
        public static string Format(string key, string fallback, params object[] args)
        {
            string fmt = Get(key, fallback);
            object[] resolved = Resolve(args);
            try
            {
                return string.Format(CultureInfo.CurrentCulture, fmt, resolved);
            }
            catch (FormatException)
            {
                try
                {
                    return string.Format(CultureInfo.CurrentCulture, fallback ?? "", resolved);
                }
                catch (FormatException)
                {
                    return fallback ?? key ?? "";
                }
            }
        }

        /// <summary>Resolve a deferred text in the current UI language.</summary>
        public static string Text(in LocText text)
        {
            if (text.Args.Length == 0) return Get(text.Key, text.Fallback);
            return Format(text.Key, text.Fallback, text.Args);
        }

        private static object[] Resolve(object[] args)
        {
            if (args == null || args.Length == 0) return Array.Empty<object>();
            var r = new object[args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                r[i] = args[i] is LocText t ? Text(t) : args[i];
            }
            return r;
        }
    }
}
