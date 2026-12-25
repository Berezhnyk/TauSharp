namespace TauSharp.Tui;

/// <summary>Conversions between sRGB and the Oklab and OKHSL color spaces.</summary>
/// <remarks>
/// A port of Björn Ottosson's reference implementation (https://bottosson.github.io/posts/colorpicker/), used under the MIT license:
///
/// Copyright (c) 2021 Björn Ottosson
///
/// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the
/// "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish,
/// distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to
/// the following conditions: The above copyright notice and this permission notice shall be included in all copies or substantial portions
/// of the Software. THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED.
/// </remarks>
internal static class Oklab
{
    internal readonly record struct Vector(double X, double Y, double Z)
    {
        public Vector Map(Func<double, double> f) => new(f(X), f(Y), f(Z));
        public double Dot(Vector other) => X * other.X + Y * other.Y + Z * other.Z;
        public double Max => Math.Max(X, Math.Max(Y, Z));
    }

    private readonly record struct Matrix(Vector A, Vector B, Vector C)
    {
        public static Vector operator *(Matrix m, Vector v) => new(m.A.Dot(v), m.B.Dot(v), m.C.Dot(v));
    }

    private static readonly Matrix LinearSrgbToLms = new(
        new(0.4122214694707629, 0.5363325372617349, 0.0514459932675022),
        new(0.2119034958178251, 0.6806995506452344, 0.1073969535369405),
        new(0.0883024591900564, 0.2817188391361215, 0.6299787016738222));
    private static readonly Matrix LmsToLab = new(
        new(0.210454268309314, 0.793617774702305, -0.0040720430116193),
        new(1.9779985324311684, -2.42859224204858, 0.450593709617411),
        new(0.0259040424655478, 0.7827717124575296, -0.8086757549230774));
    private static readonly Matrix LabToLms = new(
        new(1, 0.3963377773761749, 0.2158037573099136),
        new(1, -0.1055613458156586, -0.0638541728258133),
        new(1, -0.0894841775298119, -1.2914855480194092));
    private static readonly Matrix LmsToLinearSrgb = new(
        new(4.0767416360759583, -3.3077115392580629, 0.2309699031821043),
        new(-1.2684379732850315, 2.6097573492876882, -0.341319376002657),
        new(-0.0041960761386756, -0.7034186179359362, 1.7076146940746117));

    // For each sRGB channel: the (a, b) half-plane where it clips first, and a polynomial for the maximum saturation there.
    private static readonly ((double X, double Y) Plane, double[] K, Vector Weights)[] SaturationFit =
    [
        ((-1.8817031, -0.80936501), [1.19086277, 1.76576728, 0.59662641, 0.75515197, 0.56771245], LmsToLinearSrgb.A),
        ((1.8144408, -1.19445267), [0.73956515, -0.45954404, 0.08285427, 0.12541073, -0.14503204], LmsToLinearSrgb.B),
        ((0.13110758, 1.81333971), [1.35733652, -0.00915799, -1.1513021, -0.50559606, 0.00692167], LmsToLinearSrgb.C),
    ];

    private const double K1 = 0.206, K2 = 0.03, K3 = (1 + K1) / (1 + K2);

    public static double LightnessToOkhsl(double x) => 0.5 * (K3 * x - K1 + Math.Sqrt((K3 * x - K1) * (K3 * x - K1) + 4 * K2 * K3 * x));
    private static double LightnessFromOkhsl(double x) => (x * x + K1 * x) / (K3 * (x + K2));

    private static double Encode(double value) => value > 0.0031308 ? 1.055 * Math.Pow(value, 1 / 2.4) - 0.055 : 12.92 * value;
    private static double Decode(double value) => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    private static double Cube(double value) => value * value * value;

    public static Vector ToLinearSrgb(Vector lab) => LmsToLinearSrgb * (LabToLms * lab).Map(Cube);

    public static Vector FromRgb(RgbColor color) =>
        LmsToLab * (LinearSrgbToLms * new Vector(color.R / 255, color.G / 255, color.B / 255).Map(Decode)).Map(Math.Cbrt);

    public static RgbColor ToRgb(Vector linear)
    {
        static double Channel(double value) => Math.Round(Math.Clamp(Encode(value), 0, 1) * 255, MidpointRounding.AwayFromZero);
        return new(Channel(linear.X), Channel(linear.Y), Channel(linear.Z));
    }

    private static Vector LmsSlopes(double a, double b) => (LabToLms with { A = LabToLms.A with { X = 0 }, B = LabToLms.B with { X = 0 }, C = LabToLms.C with { X = 0 } }) * new Vector(0, a, b);

    /// <summary>Largest saturation (chroma by lightness) inside sRGB for a hue: a polynomial and one Halley step.</summary>
    private static double MaxSaturation(double a, double b)
    {
        var (_, k, weights) = SaturationFit.First(fit => fit.K == SaturationFit[2].K || fit.Plane.X * a + fit.Plane.Y * b > 1);
        var saturation = k[0] + k[1] * a + k[2] * b + k[3] * a * a + k[4] * a * b;
        var slopes = LmsSlopes(a, b);
        var lms = slopes.Map(slope => 1 + saturation * slope);
        var f = weights.Dot(lms.Map(Cube));
        var f1 = weights.Dot(new(3 * slopes.X * lms.X * lms.X, 3 * slopes.Y * lms.Y * lms.Y, 3 * slopes.Z * lms.Z * lms.Z));
        var f2 = weights.Dot(new(6 * slopes.X * slopes.X * lms.X, 6 * slopes.Y * slopes.Y * lms.Y, 6 * slopes.Z * slopes.Z * lms.Z));
        return saturation - f * f1 / (f1 * f1 - 0.5 * f * f2);
    }

    private static (double Lightness, double Chroma) Cusp(double a, double b)
    {
        var saturation = MaxSaturation(a, b);
        var lightness = Math.Cbrt(1 / ToLinearSrgb(new(1, saturation * a, saturation * b)).Max);
        return (lightness, lightness * saturation);
    }

    /// <summary>Chroma where a line of constant lightness leaves the sRGB gamut.</summary>
    private static double MaxChroma(double a, double b, double lightness, (double Lightness, double Chroma) cusp)
    {
        if (lightness <= cusp.Lightness) return cusp.Chroma * lightness / cusp.Lightness;
        var t = cusp.Chroma * (lightness - 1) / (cusp.Lightness - 1);
        var slopes = LmsSlopes(a, b);
        var lms = slopes.Map(slope => lightness + t * slope);
        var cubes = lms.Map(Cube);
        Vector first = new(3 * slopes.X * lms.X * lms.X, 3 * slopes.Y * lms.Y * lms.Y, 3 * slopes.Z * lms.Z * lms.Z);
        Vector second = new(6 * slopes.X * slopes.X * lms.X, 6 * slopes.Y * slopes.Y * lms.Y, 6 * slopes.Z * slopes.Z * lms.Z);
        double Step(Vector row)
        {
            double f = row.Dot(cubes) - 1, f1 = row.Dot(first), f2 = row.Dot(second);
            var u = f1 / (f1 * f1 - 0.5 * f * f2);
            return u >= 0 ? -f * u : double.MaxValue;
        }
        return t + Math.Min(Step(LmsToLinearSrgb.A), Math.Min(Step(LmsToLinearSrgb.B), Step(LmsToLinearSrgb.C)));
    }

    /// <summary>OKHSL's chroma reference points for a lightness and hue.</summary>
    private static (double C0, double Mid, double Max) ChromaStops(double l, double a, double b)
    {
        var cusp = Cusp(a, b);
        var max = MaxChroma(a, b, l, cusp);
        var k = max / Math.Min(l * (cusp.Chroma / cusp.Lightness), (1 - l) * (cusp.Chroma / (1 - cusp.Lightness)));
        var midS = 0.11516993 + 1 / (7.4477897 + 4.1590124 * b
            + a * (-2.19557347 + 1.75198401 * b + a * (-2.13704948 - 10.02301043 * b + a * (-4.24894561 + 5.38770819 * b + 4.69891013 * a))));
        var midT = 0.11239642 + 1 / (1.6132032 - 0.68124379 * b
            + a * (0.40370612 + 0.90148123 * b + a * (-0.27087943 + 0.6122399 * b + a * (0.00299215 - 0.45399568 * b - 0.14661872 * a))));
        var mid = 0.9 * k * Math.Sqrt(Math.Sqrt(1 / (1 / Math.Pow(l * midS, 4) + 1 / Math.Pow((1 - l) * midT, 4))));
        var c0 = Math.Sqrt(1 / (1 / Math.Pow(l * 0.4, 2) + 1 / Math.Pow((1 - l) * 0.8, 2)));
        return (c0, mid, max);
    }

    public static RgbColor FromOkhsl(double hue, double saturation, double lightness)
    {
        var l = LightnessFromOkhsl(lightness);
        var lab = new Vector(l, 0, 0);
        if (l is > 0 and < 1 && saturation > 0)
        {
            var angle = Color.NormalizeHue(hue) * Math.PI / 180;
            var (b, a) = Math.SinCos(angle);
            var (c0, mid, max) = ChromaStops(l, a, b);
            double chroma;
            if (saturation < 0.8)
            {
                var t = 1.25 * saturation;
                var k1 = 0.8 * c0;
                chroma = t * k1 / (1 - (1 - k1 / mid) * t);
            }
            else
            {
                var t = 5 * (saturation - 0.8);
                var k1 = 0.2 * mid * mid * 1.25 * 1.25 / c0;
                chroma = mid + t * k1 / (1 - (1 - k1 / (max - mid)) * t);
            }
            lab = new(l, chroma * a, chroma * b);
        }
        return ToRgb(ToLinearSrgb(lab));
    }

    public static (double Hue, double Saturation, double Lightness) ToOkhsl(RgbColor color)
    {
        var (l, a, b) = FromRgb(color);
        var chroma = double.Hypot(a, b);
        var lightness = LightnessToOkhsl(l);
        if (chroma < 1e-9 || lightness is <= 0 or >= 1) return (0, 0, lightness);
        var (c0, mid, max) = ChromaStops(l, a / chroma, b / chroma);
        double saturation;
        if (chroma < mid)
        {
            var k1 = 0.8 * c0;
            saturation = 0.8 * (chroma / (k1 + (1 - k1 / mid) * chroma));
        }
        else
        {
            var k1 = 0.2 * mid * mid * 1.25 * 1.25 / c0;
            var offset = chroma - mid;
            saturation = 0.8 + 0.2 * (offset / (k1 + (1 - k1 / (max - mid)) * offset));
        }
        return (Color.NormalizeHue(Math.Atan2(b, a) * 180 / Math.PI), Math.Clamp(saturation, 0, 1), lightness);
    }
}
