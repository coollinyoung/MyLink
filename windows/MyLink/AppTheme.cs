using System.IO;
using System.Windows;
using System.Windows.Media;

namespace MyLink;

internal sealed record ThemePalette(
    string Id,
    string Name,
    string Subtitle,
    bool IsDarkWorkspace,
    string Blue,
    string BlueSoft,
    string BlueSoftFg,
    string BlueTintBorder,
    string AppBg,
    string Surface,
    string SurfaceAlt,
    string SurfaceRowAlt,
    string SurfaceBorder,
    string Hairline,
    string Ink,
    string Quiet,
    string InputBg,
    string InputBorder,
    string ScrollThumb,
    string ScrollThumbHover,
    string SideBg,
    string SideBorder,
    string SideCardBg,
    string SideCardBorder,
    string SideInk,
    string SideMuted,
    string SideAccent,
    string SideOnline,
    string SideBtnBg,
    string SideBtnFg,
    string SideBtnBorder,
    string SideDangerBg,
    string SideDangerFg,
    string SideDangerBorder,
    string SideNavFg,
    string SideScrollThumb,
    string SideScrollHover,
    string DangerBg,
    string DangerFg,
    string DangerBorder,
    string ModalFrameBorder,
    string SwitchOffBg,
    string SwitchOffBorder,
    string BannerBg,
    string BannerFg);

internal static class AppTheme
{
    internal const string DefaultId = "navy";

    internal static readonly ThemePalette[] All =
    [
        new(
            Id: "navy",
            Name: "深海旗艦",
            Subtitle: "深靛側欄 × 雪白工作區",
            IsDarkWorkspace: false,
            Blue: "#2563EB",
            BlueSoft: "#EFF6FF",
            BlueSoftFg: "#1D4ED8",
            BlueTintBorder: "#DBEAFE",
            AppBg: "#F8FAFC",
            Surface: "#FFFFFF",
            SurfaceAlt: "#F8FAFC",
            SurfaceRowAlt: "#FAFCFF",
            SurfaceBorder: "#E2E8F0",
            Hairline: "#F1F5F9",
            Ink: "#0F172A",
            Quiet: "#64748B",
            InputBg: "#FBFCFF",
            InputBorder: "#CBD5E1",
            ScrollThumb: "#CBD5E1",
            ScrollThumbHover: "#94A3B8",
            SideBg: "#131F38",
            SideBorder: "#1E2F52",
            SideCardBg: "#1C2C4D",
            SideCardBorder: "#2A3F68",
            SideInk: "#F8FAFC",
            SideMuted: "#94A3B8",
            SideAccent: "#60A5FA",
            SideOnline: "#34D399",
            SideBtnBg: "#253A63",
            SideBtnFg: "#E2E8F0",
            SideBtnBorder: "#354F82",
            SideDangerBg: "#3B1F2B",
            SideDangerFg: "#FCA5A5",
            SideDangerBorder: "#5C2D3F",
            SideNavFg: "#CBD5E1",
            SideScrollThumb: "#344C7A",
            SideScrollHover: "#5071B0",
            DangerBg: "#FEF2F2",
            DangerFg: "#B91C1C",
            DangerBorder: "#FECACA",
            ModalFrameBorder: "#1E2F52",
            SwitchOffBg: "#E2E8F0",
            SwitchOffBorder: "#CBD5E1",
            BannerBg: "#EFF6FF",
            BannerFg: "#1E3A8A"),

        new(
            Id: "mist",
            Name: "極光霧藍",
            Subtitle: "全淺色極簡清新風",
            IsDarkWorkspace: false,
            Blue: "#2F5BEA",
            BlueSoft: "#EEF4FF",
            BlueSoftFg: "#244AD0",
            BlueTintBorder: "#DCE7FD",
            AppBg: "#F3F6FA",
            Surface: "#FFFFFF",
            SurfaceAlt: "#F6F9FD",
            SurfaceRowAlt: "#F8FAFE",
            SurfaceBorder: "#DCE5F2",
            Hairline: "#EAEFF7",
            Ink: "#0F172A",
            Quiet: "#64748B",
            InputBg: "#FBFCFF",
            InputBorder: "#C7D3E6",
            ScrollThumb: "#CBD5E1",
            ScrollThumbHover: "#94A3B8",
            SideBg: "#EBF1F9",
            SideBorder: "#D8E3F2",
            SideCardBg: "#FFFFFF",
            SideCardBorder: "#DCE5F2",
            SideInk: "#0F172A",
            SideMuted: "#5E718D",
            SideAccent: "#244AD0",
            SideOnline: "#059669",
            SideBtnBg: "#EEF4FF",
            SideBtnFg: "#1D4ED8",
            SideBtnBorder: "#D8E4FA",
            SideDangerBg: "#FEF2F2",
            SideDangerFg: "#B91C1C",
            SideDangerBorder: "#FECACA",
            SideNavFg: "#334155",
            SideScrollThumb: "#C5D2E6",
            SideScrollHover: "#94A3B8",
            DangerBg: "#FEF2F2",
            DangerFg: "#B91C1C",
            DangerBorder: "#FECACA",
            ModalFrameBorder: "#D0DCEF",
            SwitchOffBg: "#E2E8F0",
            SwitchOffBorder: "#CBD5E1",
            BannerBg: "#EEF4FF",
            BannerFg: "#1E3A8A"),

        new(
            Id: "midnight",
            Name: "午夜暗影",
            Subtitle: "全深色夜間護眼模式",
            IsDarkWorkspace: true,
            Blue: "#3B82F6",
            BlueSoft: "#1E2E4A",
            BlueSoftFg: "#93C5FD",
            BlueTintBorder: "#2D456B",
            AppBg: "#0F172A",
            Surface: "#182235",
            SurfaceAlt: "#1E293B",
            SurfaceRowAlt: "#1B263B",
            SurfaceBorder: "#2B3952",
            Hairline: "#26344B",
            Ink: "#F1F5F9",
            Quiet: "#94A3B8",
            InputBg: "#0F172A",
            InputBorder: "#334155",
            ScrollThumb: "#334155",
            ScrollThumbHover: "#475569",
            SideBg: "#090E1A",
            SideBorder: "#1A2438",
            SideCardBg: "#141D2F",
            SideCardBorder: "#24324B",
            SideInk: "#F1F5F9",
            SideMuted: "#94A3B8",
            SideAccent: "#38BDF8",
            SideOnline: "#34D399",
            SideBtnBg: "#1E2B42",
            SideBtnFg: "#E2E8F0",
            SideBtnBorder: "#2E4163",
            SideDangerBg: "#3B1D2A",
            SideDangerFg: "#FCA5A5",
            SideDangerBorder: "#5C2D3F",
            SideNavFg: "#CBD5E1",
            SideScrollThumb: "#293752",
            SideScrollHover: "#3D5278",
            DangerBg: "#361B24",
            DangerFg: "#FCA5A5",
            DangerBorder: "#5E2B39",
            ModalFrameBorder: "#2B3952",
            SwitchOffBg: "#334155",
            SwitchOffBorder: "#475569",
            BannerBg: "#1E2E4A",
            BannerFg: "#BFDBFE"),

        new(
            Id: "forest",
            Name: "森霧翡翠",
            Subtitle: "深松綠側欄 × 溫潤護眼",
            IsDarkWorkspace: false,
            Blue: "#0D9488",
            BlueSoft: "#E6F7F5",
            BlueSoftFg: "#0F766E",
            BlueTintBorder: "#BFEAE4",
            AppBg: "#F5F8F7",
            Surface: "#FFFFFF",
            SurfaceAlt: "#F4F8F7",
            SurfaceRowAlt: "#F8FBFA",
            SurfaceBorder: "#D9E6E2",
            Hairline: "#E6F0ED",
            Ink: "#0F2420",
            Quiet: "#526B66",
            InputBg: "#FAFDFC",
            InputBorder: "#C5DBD5",
            ScrollThumb: "#C1D6D0",
            ScrollThumbHover: "#8FAEA5",
            SideBg: "#122B27",
            SideBorder: "#1E423C",
            SideCardBg: "#1A3B35",
            SideCardBorder: "#27544C",
            SideInk: "#F0FDFA",
            SideMuted: "#99BEB6",
            SideAccent: "#5EEAD4",
            SideOnline: "#34D399",
            SideBtnBg: "#234D45",
            SideBtnFg: "#CCFBF1",
            SideBtnBorder: "#2F665C",
            SideDangerBg: "#3B2026",
            SideDangerFg: "#FCA5A5",
            SideDangerBorder: "#5C2E39",
            SideNavFg: "#CCFBF1",
            SideScrollThumb: "#2A5950",
            SideScrollHover: "#3D7A6E",
            DangerBg: "#FEF2F2",
            DangerFg: "#B91C1C",
            DangerBorder: "#FECACA",
            ModalFrameBorder: "#1E423C",
            SwitchOffBg: "#D7E6E1",
            SwitchOffBorder: "#BBD2CB",
            BannerBg: "#E6F7F5",
            BannerFg: "#115E59"),
    ];

    internal static ThemePalette Find(string? id) =>
        All.FirstOrDefault(t => string.Equals(t.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? All[0];

    internal static string DefaultStorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyLink", "Client", "theme");

    internal static string LoadSavedId(string? path = null)
    {
        try
        {
            string file = path ?? DefaultStorePath;
            if (!File.Exists(file)) return DefaultId;
            return Find(File.ReadAllText(file)).Id;
        }
        catch { return DefaultId; }
    }

    internal static void SaveId(string id, string? path = null)
    {
        try
        {
            string file = path ?? DefaultStorePath;
            string? dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(file, Find(id).Id);
        }
        catch { }
    }

    private static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    internal static void Apply(ResourceDictionary resources, ThemePalette t)
    {
        resources["Blue"] = Brush(t.Blue);
        resources["BlueSoft"] = Brush(t.BlueSoft);
        resources["BlueSoftFg"] = Brush(t.BlueSoftFg);
        resources["BlueTintBorder"] = Brush(t.BlueTintBorder);
        resources["AppBg"] = Brush(t.AppBg);
        resources["Surface"] = Brush(t.Surface);
        resources["SurfaceAlt"] = Brush(t.SurfaceAlt);
        resources["SurfaceRowAlt"] = Brush(t.SurfaceRowAlt);
        resources["SurfaceBorder"] = Brush(t.SurfaceBorder);
        resources["Hairline"] = Brush(t.Hairline);
        resources["Ink"] = Brush(t.Ink);
        resources["Quiet"] = Brush(t.Quiet);
        resources["InputBg"] = Brush(t.InputBg);
        resources["InputBorder"] = Brush(t.InputBorder);
        resources["ScrollThumb"] = Brush(t.ScrollThumb);
        resources["ScrollThumbHover"] = Brush(t.ScrollThumbHover);
        resources["SideBg"] = Brush(t.SideBg);
        resources["SideBorder"] = Brush(t.SideBorder);
        resources["SideCardBg"] = Brush(t.SideCardBg);
        resources["SideCardBorder"] = Brush(t.SideCardBorder);
        resources["SideInk"] = Brush(t.SideInk);
        resources["SideMuted"] = Brush(t.SideMuted);
        resources["SideAccent"] = Brush(t.SideAccent);
        resources["SideOnline"] = Brush(t.SideOnline);
        resources["SideBtnBg"] = Brush(t.SideBtnBg);
        resources["SideBtnFg"] = Brush(t.SideBtnFg);
        resources["SideBtnBorder"] = Brush(t.SideBtnBorder);
        resources["SideDangerBg"] = Brush(t.SideDangerBg);
        resources["SideDangerFg"] = Brush(t.SideDangerFg);
        resources["SideDangerBorder"] = Brush(t.SideDangerBorder);
        resources["SideNavFg"] = Brush(t.SideNavFg);
        resources["SideScrollThumb"] = Brush(t.SideScrollThumb);
        resources["SideScrollHover"] = Brush(t.SideScrollHover);
        resources["DangerBg"] = Brush(t.DangerBg);
        resources["DangerFg"] = Brush(t.DangerFg);
        resources["DangerBorder"] = Brush(t.DangerBorder);
        resources["ModalFrameBorder"] = Brush(t.ModalFrameBorder);
        resources["SwitchOffBg"] = Brush(t.SwitchOffBg);
        resources["SwitchOffBorder"] = Brush(t.SwitchOffBorder);
        resources["BannerBg"] = Brush(t.BannerBg);
        resources["BannerFg"] = Brush(t.BannerFg);
    }
}
