using System;
using System.IO;
using System.Reflection;
using System.Xml.Serialization;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DS4WindowsTests
{
    // Phase 3 coverage: options DTO (profile XML), clone/copy semantics used by
    // ProfileDTO MapFrom/MapTo, UI choice lists, and the profile-backed provider
    // pattern that replaces the standalone JSON in MouseAim.
    [TestClass]
    public class MouseAimOptionsTests
    {
        private static XmlSerializer Serializer => new XmlSerializer(typeof(MouseAimOptions));

        [TestMethod]
        public void XmlRoundTrip_PreservesAllFields()
        {
            var o = new MouseAimOptions
            {
                Enabled = true,
                Sensitivity = 1.75,
                FullSpeedPxPerSec = 3200,
                Smoothing = 0.42,
                InvertX = true,
                InvertY = false,
                TargetStick = MouseAimStickTarget.Left,
                Mode = MouseAimMode.Position,
                SmoothingType = MouseAimSmoothing.OneEuro,
                OneEuroMinCutoff = 2.2,
                OneEuroBeta = 0.8,
                BindButtons = false,
                LmbButton = "",
                RmbButton = "Start",
                MmbButton = "Down"
            };

            string xml;
            using (var sw = new StringWriter())
            {
                Serializer.Serialize(sw, o);
                xml = sw.ToString();
            }

            using (var sr = new StringReader(xml))
            {
                var back = (MouseAimOptions)Serializer.Deserialize(sr);
                Assert.AreEqual(o.Enabled, back.Enabled);
                Assert.AreEqual(o.Sensitivity, back.Sensitivity);
                Assert.AreEqual(o.FullSpeedPxPerSec, back.FullSpeedPxPerSec);
                Assert.AreEqual(o.Smoothing, back.Smoothing);
                Assert.AreEqual(o.InvertX, back.InvertX);
                Assert.AreEqual(o.InvertY, back.InvertY);
                Assert.AreEqual(o.TargetStick, back.TargetStick);
                Assert.AreEqual(o.Mode, back.Mode);
                Assert.AreEqual(o.SmoothingType, back.SmoothingType);
                Assert.AreEqual(o.OneEuroMinCutoff, back.OneEuroMinCutoff);
                Assert.AreEqual(o.OneEuroBeta, back.OneEuroBeta);
                Assert.AreEqual(o.BindButtons, back.BindButtons);
                Assert.AreEqual(o.LmbButton, back.LmbButton);
                Assert.AreEqual(o.RmbButton, back.RmbButton);
                Assert.AreEqual(o.MmbButton, back.MmbButton);
            }
        }

        [TestMethod]
        public void XmlSerialization_OmitsUiOnlyMembers()
        {
            string xml;
            using (var sw = new StringWriter())
            {
                Serializer.Serialize(sw, new MouseAimOptions());
                xml = sw.ToString();
            }

            StringReader sr = new StringReader(xml);
            var back = (MouseAimOptions)Serializer.Deserialize(sr);
            // Read-only choice lists and constants must not be serialized
            Assert.IsFalse(xml.Contains("ModeChoices"));
            Assert.IsFalse(xml.Contains("StickTargetChoices"));
            Assert.IsFalse(xml.Contains("SmoothingTypeChoices"));
            Assert.IsFalse(xml.Contains("ButtonChoices"));
            Assert.IsFalse(xml.Contains("UnboundButton"));
            // And a plain deserialized instance still works with defaults
            Assert.AreEqual(MouseAimOptions.Load().FullSpeedPxPerSec, back.FullSpeedPxPerSec);
        }

        [TestMethod]
        public void LegacyPartialXml_KeepsDefaults()
        {
            string oldXml = "<MouseAimOptions xmlns=\"\"><Enabled>true</Enabled><Sensitivity>2</Sensitivity></MouseAimOptions>";
            MouseAimOptions legacy;
            using (var sr = new StringReader(oldXml))
            {
                legacy = (MouseAimOptions)Serializer.Deserialize(sr);
            }

            Assert.IsTrue(legacy.Enabled);
            Assert.AreEqual(2, legacy.Sensitivity);
            Assert.AreEqual(1200, legacy.FullSpeedPxPerSec);
            Assert.AreEqual("RT", legacy.LmbButton);
            Assert.IsTrue(legacy.BindButtons);
        }

        [TestMethod]
        public void AdsSensitivity_PersistsCopiesAndScalesOnlyInAds()
        {
            // Old profiles (no element) keep the old behaviour: same degrees per count in ADS.
            using (var sr = new StringReader("<MouseAimOptions xmlns=\"\"><DegPerCount>0.1</DegPerCount></MouseAimOptions>"))
            {
                var legacy = (MouseAimOptions)Serializer.Deserialize(sr);
                Assert.AreEqual(1.0, legacy.AdsSensitivity);
                Assert.AreEqual(0.1, legacy.MouseLikeDegPerCount(true), 1e-12);
            }

            var o = new MouseAimOptions { DegPerCount = 0.1, AdsSensitivity = 0.25 };
            string xml;
            using (var sw = new StringWriter()) { Serializer.Serialize(sw, o); xml = sw.ToString(); }
            StringAssert.Contains(xml, "<AdsSensitivity>0.25</AdsSensitivity>");
            using (var sr = new StringReader(xml))
            {
                Assert.AreEqual(0.25, ((MouseAimOptions)Serializer.Deserialize(sr)).AdsSensitivity);
            }

            var d = new MouseAimOptions();
            d.CopyFrom(o);
            Assert.AreEqual(0.25, d.AdsSensitivity);

            Assert.AreEqual(0.1, o.MouseLikeDegPerCount(false), 1e-12);
            Assert.AreEqual(0.025, o.MouseLikeDegPerCount(true), 1e-12);
        }

        [TestMethod]
        public void GameAdsRatio_ComesFromTheCalibratedCurves()
        {
            const string hip = "0.1607:27.78;0.2607:109.8;0.4:295.8;0.55:569.52;0.7:888.48;0.85:1121.44;1:1672.95";
            const string ads = "0.1607:6.38;0.2607:16.62;0.4:57.99;0.55:112.46;0.7:187.98;0.85:283.11;1:410.18";
            Assert.AreEqual(410.18 / 1672.95, MouseAimOptions.GameAdsRatio(0.0207, hip, ads), 1e-6);
            Assert.IsTrue(double.IsNaN(MouseAimOptions.GameAdsRatio(0.0207, hip, "")));
        }

        [TestMethod]
        public void Clone_IsIndependentCopy()
        {
            var o = new MouseAimOptions { Sensitivity = 1.75, Enabled = true };
            var c = o.Clone();
            c.Sensitivity = 99;
            c.Enabled = false;

            Assert.AreEqual(1.75, o.Sensitivity);
            Assert.IsTrue(o.Enabled);
            Assert.AreEqual(99, c.Sensitivity);
            Assert.IsFalse(c.Enabled);
        }

        [TestMethod]
        public void CopyFrom_CopiesEveryField_AndToleratesNull()
        {
            var o = new MouseAimOptions
            {
                Enabled = true,
                Sensitivity = 3,
                FullSpeedPxPerSec = 900,
                Smoothing = 0.1,
                InvertX = true,
                InvertY = true,
                TargetStick = MouseAimStickTarget.Left,
                Mode = MouseAimMode.Position,
                SmoothingType = MouseAimSmoothing.OneEuro,
                OneEuroMinCutoff = 4,
                OneEuroBeta = 2,
                BindButtons = false,
                LmbButton = "LB",
                RmbButton = "",
                MmbButton = "RS"
            };
            var d = new MouseAimOptions();
            d.CopyFrom(o);

            Assert.AreEqual(o.Enabled, d.Enabled);
            Assert.AreEqual(o.Sensitivity, d.Sensitivity);
            Assert.AreEqual(o.FullSpeedPxPerSec, d.FullSpeedPxPerSec);
            Assert.AreEqual(o.Smoothing, d.Smoothing);
            Assert.AreEqual(o.InvertX, d.InvertX);
            Assert.AreEqual(o.InvertY, d.InvertY);
            Assert.AreEqual(o.TargetStick, d.TargetStick);
            Assert.AreEqual(o.Mode, d.Mode);
            Assert.AreEqual(o.SmoothingType, d.SmoothingType);
            Assert.AreEqual(o.OneEuroMinCutoff, d.OneEuroMinCutoff);
            Assert.AreEqual(o.OneEuroBeta, d.OneEuroBeta);
            Assert.AreEqual(o.BindButtons, d.BindButtons);
            Assert.AreEqual(o.LmbButton, d.LmbButton);
            Assert.AreEqual(o.RmbButton, d.RmbButton);
            Assert.AreEqual(o.MmbButton, d.MmbButton);

            double before = d.Sensitivity;
            d.CopyFrom(null);
            Assert.AreEqual(before, d.Sensitivity);
        }

        [TestMethod]
        public void UiChoiceLists_AreStableForBindings()
        {
            var o = new MouseAimOptions();
            Assert.AreEqual(2, o.ModeChoices.Length);
            Assert.AreEqual(2, o.StickTargetChoices.Length);
            Assert.AreEqual(2, o.SmoothingTypeChoices.Length);
            Assert.AreEqual("", o.ButtonChoices[0]);
            StringArrayContains(o.ButtonChoices, "RT");
            StringArrayContains(o.ButtonChoices, "RB");
            StringArrayContains(o.ButtonChoices, "LB");
            StringArrayContains(o.ButtonChoices, "LS");
            StringArrayContains(o.ButtonChoices, "RS");
            StringArrayContains(o.ButtonChoices, "Start");
            StringArrayContains(o.ButtonChoices, "Right");
        }

        [TestMethod]
        public void ProviderMode_MutatesProfileOptions_NotLegacyJson()
        {
            string jsonPath = Path.Combine(Global.localAppDataPpath, "mouseaim.json");
            bool hadJson = File.Exists(jsonPath);
            string jsonBefore = hadJson ? File.ReadAllText(jsonPath) : null;
            try
            {
                var ma = MouseAim.Instance;
                var profileOpt = new MouseAimOptions { Enabled = false };
                ma.OptionsProvider = () => profileOpt;
                try
                {
                    ma.SetEnabled(true);
                    Assert.IsTrue(profileOpt.Enabled);
                    Assert.IsTrue(ma.IsEnabled);

                    // Swapping the active profile instance re-syncs capture state
                    var otherOpt = new MouseAimOptions { Enabled = false };
                    ma.OptionsProvider = () => otherOpt;
                    Sync(ma);
                    Assert.IsFalse(ma.IsEnabled);

                    // In-place edits on the live instance apply as well
                    otherOpt.Enabled = true;
                    Sync(ma);
                    Assert.IsTrue(ma.IsEnabled);

                    // Legacy JSON untouched while a provider owns the options
                    if (hadJson)
                    {
                        Assert.AreEqual(jsonBefore, File.ReadAllText(jsonPath));
                    }
                    else
                    {
                        Assert.IsFalse(File.Exists(jsonPath));
                    }
                }
                finally
                {
                    ma.OptionsProvider = null;
                }
            }
            finally
            {
                // Leave the singleton in its original capture state
                MouseAim.Instance.SetEnabled(false);
            }
        }

        private static void StringArrayContains(string[] arr, string value)
        {
            foreach (string s in arr)
            {
                if (s == value) return;
            }
            Assert.Fail($"Choice list missing entry: {value}");
        }

        private static void Sync(MouseAim ma)
        {
            MethodInfo sync = typeof(MouseAim).GetMethod("SyncWithOptions", BindingFlags.NonPublic | BindingFlags.Instance);
            sync.Invoke(ma, new object[] { false });
        }
    }
}
