using Microsoft.AspNetCore.Components;

namespace MainService.Components;

/// <summary>Monochromatyczne ikony outline (inline SVG, stroke=currentColor) — wspólne dla całego UI.</summary>
public static class UiIcons
{
    /// <summary>Ikona pliku wg kategorii widoku „Pliki".</summary>
    public static MarkupString Category(string category) => category switch
    {
        "audio" => Ic("audio"),
        "transkrypcje" => Ic("file-text"),
        _ => Ic("file")
    };

    public static MarkupString Ic(string name)
    {
        string body = name switch
        {
            "chev-r"      => "<polyline points='9 6 15 12 9 18'/>",
            "chev-d"      => "<polyline points='6 9 12 15 18 9'/>",
            "folder"      => "<path d='M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z'/>",
            "folder-open" => "<path d='M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2'/><path d='M3 9h16.5a1.5 1.5 0 0 1 1.46 1.84l-1.4 6A1.5 1.5 0 0 1 18.1 18H4a1 1 0 0 1-1-1z'/>",
            "folder-plus" => "<path d='M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z'/><line x1='12' y1='10' x2='12' y2='16'/><line x1='9' y1='13' x2='15' y2='13'/>",
            "file"        => "<path d='M14 3v4a1 1 0 0 0 1 1h4'/><path d='M17 21H7a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h7l5 5v11a2 2 0 0 1-2 2z'/>",
            "file-text"   => "<path d='M14 3v4a1 1 0 0 0 1 1h4'/><path d='M17 21H7a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h7l5 5v11a2 2 0 0 1-2 2z'/><line x1='9' y1='13' x2='15' y2='13'/><line x1='9' y1='17' x2='13' y2='17'/>",
            "audio"       => "<path d='M3 15v-3a9 9 0 0 1 18 0v3'/><path d='M21 16a2 2 0 0 1-2 2h-1v-6h1a2 2 0 0 1 2 2z'/><path d='M3 16a2 2 0 0 0 2 2h1v-6H5a2 2 0 0 0-2 2z'/>",
            "upload"      => "<path d='M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4'/><polyline points='7 10 12 5 17 10'/><line x1='12' y1='5' x2='12' y2='16'/>",
            "download"    => "<path d='M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4'/><polyline points='7 10 12 15 17 10'/><line x1='12' y1='15' x2='12' y2='3'/>",
            "external"    => "<path d='M15 3h6v6'/><path d='M10 14 21 3'/><path d='M21 14v5a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5'/>",
            "refresh"     => "<path d='M21 12a9 9 0 1 1-2.64-6.36'/><polyline points='21 3 21 9 15 9'/>",
            "eye"         => "<path d='M2 12s3.5-7 10-7 10 7 10 7-3.5 7-10 7-10-7-10-7z'/><circle cx='12' cy='12' r='3'/>",
            "play"        => "<polygon points='6 4 20 12 6 20 6 4'/>",
            "plus"        => "<line x1='12' y1='5' x2='12' y2='19'/><line x1='5' y1='12' x2='19' y2='12'/>",
            "trash"       => "<polyline points='3 6 5 6 21 6'/><path d='M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6m3 0V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2'/><line x1='10' y1='11' x2='10' y2='17'/><line x1='14' y1='11' x2='14' y2='17'/>",
            "close"       => "<line x1='18' y1='6' x2='6' y2='18'/><line x1='6' y1='6' x2='18' y2='18'/>",
            "check"       => "<polyline points='20 6 9 17 4 12'/>",
            "clock"       => "<circle cx='12' cy='12' r='9'/><polyline points='12 7 12 12 15 14'/>",
            "alert"       => "<path d='M12 9v4'/><path d='M12 17h.01'/><path d='M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z'/>",
            "list"        => "<line x1='8' y1='6' x2='21' y2='6'/><line x1='8' y1='12' x2='21' y2='12'/><line x1='8' y1='18' x2='21' y2='18'/><line x1='3' y1='6' x2='3.5' y2='6'/><line x1='3' y1='12' x2='3.5' y2='12'/><line x1='3' y1='18' x2='3.5' y2='18'/>",
            "tree"        => "<path d='M21 12h-8'/><path d='M21 6H8'/><path d='M21 18h-8'/><path d='M4 6v4a2 2 0 0 0 2 2h3'/><path d='M4 10v6a2 2 0 0 0 2 2h3'/>",
            "dots"        => "<circle cx='12' cy='5' r='1.4' fill='currentColor' stroke='none'/><circle cx='12' cy='12' r='1.4' fill='currentColor' stroke='none'/><circle cx='12' cy='19' r='1.4' fill='currentColor' stroke='none'/>",
            "server"      => "<rect x='3' y='4' width='18' height='7' rx='2'/><rect x='3' y='13' width='18' height='7' rx='2'/><line x1='7' y1='7.5' x2='7.01' y2='7.5'/><line x1='7' y1='16.5' x2='7.01' y2='16.5'/>",
            "send"        => "<line x1='22' y1='2' x2='11' y2='13'/><polygon points='22 2 15 22 11 13 2 9 22 2'/>",
            "chat"        => "<path d='M21 11.5a8.38 8.38 0 0 1-.9 3.8 8.5 8.5 0 0 1-7.6 4.7 8.38 8.38 0 0 1-3.8-.9L3 21l1.9-5.7a8.38 8.38 0 0 1-.9-3.8 8.5 8.5 0 0 1 4.7-7.6 8.38 8.38 0 0 1 3.8-.9h.5a8.48 8.48 0 0 1 8 8v.5z'/>",
            _             => ""
        };
        bool fill = name == "play";
        return (MarkupString)(
            $"<svg class='i' viewBox='0 0 24 24' fill='{(fill ? "currentColor" : "none")}' " +
            $"stroke='currentColor' stroke-width='1.9' stroke-linecap='round' stroke-linejoin='round'>{body}</svg>");
    }
}
