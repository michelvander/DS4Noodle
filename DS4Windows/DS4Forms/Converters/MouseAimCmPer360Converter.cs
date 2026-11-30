using System;
using System.Globalization;
using System.Windows.Data;
using DS4Windows;

namespace DS4WinWPF.DS4Forms.Converters
{
    /// <summary>
    /// [degrees per count, mouse DPI(, ADS multiplier)] -> "≈ 52 cm per 360° at 800 DPI" (live, bound to the
    /// two input boxes by ElementName so it updates while typing/spinning).
    /// </summary>
    public class MouseAimCmPer360Converter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            double deg = ToDouble(values, 0);
            double dpi = ToDouble(values, 1);
            // Optional third value: ADS sensitivity multiplier (shows the ADS distance instead).
            bool ads = values != null && values.Length > 2;
            if (ads) deg *= ToDouble(values, 2);
            double cm = MouseLikeMath.CmPer360(deg, dpi);
            if (double.IsNaN(cm))
            {
                return Loc.Get("MouseAim.CmPer360.Unknown", "Enter the mouse DPI to see the distance per 360°.");
            }
            return ads
                ? Loc.Format("MouseAim.CmPer360.Ads", "In ADS: ≈ {0:F1} cm of mouse movement per 360° turn", cm)
                : Loc.Format("MouseAim.CmPer360", "≈ {0:F1} cm of mouse movement per 360° turn at {1:F0} DPI", cm, dpi);
        }

        private static double ToDouble(object[] values, int i)
        {
            if (values == null || values.Length <= i || values[i] == null) return double.NaN;
            try { return System.Convert.ToDouble(values[i], CultureInfo.InvariantCulture); }
            catch { return double.NaN; }
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}
