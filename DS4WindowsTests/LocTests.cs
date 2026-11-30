using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using DS4Windows;

namespace DS4WindowsTests
{
    /// <summary>
    /// Translation helper and the Mouse Aim keys: every fork key exists in English and
    /// pt-BR with the same placeholders (a mismatch would throw in string.Format at runtime).
    /// </summary>
    [TestClass]
    public class LocTests
    {
        private static readonly Regex Placeholder = new Regex(@"\{(\d+)(?:[,:][^}]*)?\}");

        private static Dictionary<string, string> Load(CultureInfo culture)
        {
            var result = new Dictionary<string, string>();
            ResourceSet set = DS4WinWPF.Translations.Strings.ResourceManager.GetResourceSet(culture, true, false);
            Assert.IsNotNull(set, $"no resource set for '{culture.Name}'");
            foreach (DictionaryEntry e in set)
            {
                if (e.Value is string v) result[(string)e.Key] = v;
            }
            return result;
        }

        private static bool IsForkKey(string key) =>
            key.StartsWith("MouseAim.") || key.StartsWith("MouseAimLab.") ||
            key.StartsWith("MouseAimCal.") || key.StartsWith("MouseAimTray.");

        private static string Placeholders(string text) =>
            string.Join(",", Placeholder.Matches(text).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x));

        [TestMethod]
        public void Loc_MissingKeyReturnsFallback()
        {
            Assert.AreEqual("fallback text", Loc.Get("No.Such.Key.Anywhere", "fallback text"));
            Assert.AreEqual("x 3", Loc.Format("No.Such.Key.Anywhere", "x {0}", 3));
        }

        [TestMethod]
        public void Loc_NestedLocTextIsResolved()
        {
            var inner = new LocText("No.Such.Key.Inner", "inner {0}", 7);
            Assert.AreEqual("outer [inner 7]", Loc.Format("No.Such.Key.Outer", "outer [{0}]", inner));
            Assert.AreEqual("outer [inner 7]", new LocText("k", "outer [{0}]", inner).ToString());
            Assert.AreEqual("", default(LocText).ToString());
        }

        [TestMethod]
        public void ForkKeys_ExistInEnglishAndPtBrWithSamePlaceholders()
        {
            Dictionary<string, string> en = Load(CultureInfo.InvariantCulture);
            Dictionary<string, string> pt = Load(new CultureInfo("pt-BR"));
            var forkKeys = en.Keys.Where(IsForkKey).ToList();
            Assert.IsTrue(forkKeys.Count > 100, $"only {forkKeys.Count} Mouse Aim keys found");
            foreach (string key in forkKeys)
            {
                Assert.IsTrue(pt.ContainsKey(key), $"pt-BR missing {key}");
                Assert.AreEqual(Placeholders(en[key]), Placeholders(pt[key]), $"placeholders differ for {key}");
            }
        }

        [TestMethod]
        public void PtBr_UsesTranslationAndDecimalComma()
        {
            CultureInfo ui = CultureInfo.CurrentUICulture, cc = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
                Assert.AreEqual("analógico 12,5%", Loc.Format("MouseAimCal.StickNow", "stick {0:F1}%", 12.5));
                string turn = Loc.Text(MouseAimCalibration.TurnLabel(1080));
                Assert.AreEqual("3 voltas INTEIRAS (3 x 360°)", turn);
            }
            finally
            {
                CultureInfo.CurrentUICulture = ui;
                CultureInfo.CurrentCulture = cc;
            }
        }
    }
}
