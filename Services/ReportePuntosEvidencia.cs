using QuestPDF.Fluent;
using QuestPDF.Infrastructure;
using velios.Api.Models.ReporteMaterialidad;

namespace velios.Api.Services;

/// <summary>
/// Asigna a cada evidencia el punto/grupo del mapa de ruta al que pertenece
/// y dibuja la etiqueta correspondiente en las páginas de evidencia.
/// Compartido por el reporte preliminar y el reporte final.
/// </summary>
internal static class ReportePuntosEvidencia
{
    public const string SinPunto = "Sin ubicación de ruta";

    private const int MaxCaracteresDireccion = 95;

    /// <summary>
    /// Marca <see cref="EvidenciaReporteDto.PuntoOrden"/> y
    /// <see cref="EvidenciaReporteDto.PuntoEtiqueta"/> usando los puntos que ya
    /// calculó el mapa de ruta. Las evidencias que no pertenecen a ningún punto
    /// quedan etiquetadas como "Sin ubicación de ruta".
    /// </summary>
    public static void Asignar(MapaRutaReporteDto? mapa, IEnumerable<EvidenciaReporteDto> evidencias)
    {
        var lista = evidencias as IList<EvidenciaReporteDto> ?? evidencias.ToList();
        var porId = lista.ToDictionary(e => e.EvidenciaId);

        if (mapa is not null)
        {
            foreach (var punto in mapa.Puntos)
            {
                var delPunto = punto.EvidenciaIds
                    .Where(porId.ContainsKey)
                    .Select(id => porId[id])
                    .ToList();

                if (delPunto.Count == 0) continue;

                var direccion = delPunto
                    .Select(e => e.DireccionFormateada)
                    .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))
                    ?? delPunto.Select(e => e.Direccion).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))
                    ?? "Sin dirección registrada";

                var etiqueta = ReporteLayout.Truncar(direccion, MaxCaracteresDireccion);

                foreach (var evidencia in delPunto)
                {
                    evidencia.PuntoOrden = punto.Orden;
                    evidencia.PuntoEtiqueta = etiqueta;
                }
            }
        }

        foreach (var evidencia in lista)
        {
            if (!evidencia.PuntoOrden.HasValue)
                evidencia.PuntoEtiqueta = SinPunto;
        }
    }

    /// <summary>
    /// Reordena las evidencias para el paginado del reporte. Primero manda la
    /// ubicación de la ruta (Ubicación 1, 2, 3...) para que el paginado siga la
    /// secuencia ascendente del recorrido y cada ubicación quede agrupada; dentro
    /// de cada ubicación se respeta la fecha de captura y, por último, el Id.
    /// Las evidencias sin ubicación de ruta quedan al final, ordenadas por fecha.
    /// </summary>
    public static void OrdenarParaReporte(IList<EvidenciaReporteDto> evidencias)
    {
        var ordenadas = evidencias
            .OrderBy(e => e.PuntoOrden ?? int.MaxValue)
            .ThenBy(e => e.DateCreated)
            .ThenBy(e => e.EvidenciaId)
            .ToList();

        evidencias.Clear();
        foreach (var evidencia in ordenadas)
        {
            evidencias.Add(evidencia);
        }
    }

    /// <summary>Texto que se muestra en el badge de la página de evidencia.</summary>
    public static string Texto(EvidenciaReporteDto evidencia)
        => evidencia.PuntoOrden.HasValue
            ? $"Ubicación {evidencia.PuntoOrden.Value} — {evidencia.PuntoEtiqueta}"
            : (evidencia.PuntoEtiqueta ?? SinPunto);

    /// <summary>
    /// Dibuja el badge bajo el título "EVIDENCIA XX" usando la misma paleta
    /// de las tarjetas del reporte.
    /// </summary>
    public static void Render(IContainer container, EvidenciaReporteDto evidencia)
    {
        var tienePunto = evidencia.PuntoOrden.HasValue;

        container
            .Background(tienePunto ? "#FFF7F2" : "#F9FAFB")
            .Border(1)
            .BorderColor(tienePunto ? "#F15A24" : "#D1D5DB")
            .CornerRadius(4)
            .PaddingVertical(4)
            .PaddingHorizontal(8)
            .Row(row =>
            {
                row.AutoItem().AlignMiddle().Width(9).Height(11)
                    .Image(IconosReporte.Pin(tienePunto ? "#F15A24" : "#9CA3AF"))
                    .FitArea();

                row.ConstantItem(6);

                row.RelativeItem().AlignMiddle().Text(text =>
                {
                    text.ClampLines(1);

                    if (tienePunto)
                    {
                        text.Span($"Ubicación {evidencia.PuntoOrden!.Value}")
                            .Bold().FontSize(9.5f).FontColor("#C2410C");
                        text.Span("  ·  ")
                            .FontSize(9).FontColor("#F15A24");
                        text.Span(evidencia.PuntoEtiqueta ?? string.Empty)
                            .SemiBold().FontSize(9).FontColor("#24364D");
                    }
                    else
                    {
                        text.Span(SinPunto)
                            .SemiBold().FontSize(9).FontColor("#6B7280");
                    }
                });
            });
    }
}
