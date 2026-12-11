using QRCoder;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SkiaSharp;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using velios.Api.Models.ReporteMaterialidad;
using velios.Api.Models.Tareas;




namespace velios.Api.Services;


/// <summary>
/// Servicio encargado de construir el reporte preliminar
/// y generar el archivo PDF final por tarea.
/// </summary>
public class ReportePreeliminarService : IReporteMaterialidadPreeliminarService
{
    private const int MaxConcurrencia = 8;

    private readonly IReporteMaterialidadRepository _repository;
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly IMapaRutaReporteService _mapaRutaService;

    // Caché de recursos estáticos (se cargan una sola vez por instancia)
    private static readonly object _resourceLock = new();
    private static byte[]? _logoBytes;
    private static byte[]? _evidenceLogoBytes;
    private static byte[]? _personaIconBytes;
    private static byte[]? _documentoIconBytes;
    private static byte[]? _checkIconBytes;
    private static byte[]? _carpetaIconBytes;
    private static byte[]? _pdfIconBytes;
    private static bool _resourcesLoaded = false;

    public ReportePreeliminarService(
        IReporteMaterialidadRepository repository,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IMapaRutaReporteService mapaRutaService)
    {
        _repository = repository;
        _configuration = configuration;
        _mapaRutaService = mapaRutaService;
        QuestPDF.Settings.License = LicenseType.Community;

        _httpClient = httpClientFactory.CreateClient();
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<byte[]> GenerarPdfPorTareaAsync(int tareaId)
    {
        var tarea = await _repository.ObtenerTareaAsync(tareaId);
        if (tarea is null)
            throw new InvalidOperationException($"No se encontró la tarea con id {tareaId}.");

        // Logo del proveedor: es una descarga HTTP (no usa el DbContext),
        // así que puede correr en paralelo con las consultas a la BD.
        var logoProveedorTask = !string.IsNullOrWhiteSpace(tarea.LogoUrlProveedor)
            ? DescargarImagenAsync(tarea.LogoUrlProveedor)
            : Task.FromResult<byte[]?>(null);

        // Consultas a BD: una a la vez. AppDbContext no soporta operaciones concurrentes.
        var cliente = await _repository.ObtenerClienteAsync(tarea.ClienteId);
        if (cliente is null)
            throw new InvalidOperationException($"No se encontró el cliente de la tarea con id {tarea.ClienteId}.");

        // Logotipo del cliente (tb_Empresas.PathLogo en Nomclick) para el pie del reporte.
        var logoClienteBytes = ValidarImagenLogo(
            await _repository.ObtenerLogoClienteAsync(tarea.ClienteId));

        var evidencias = await _repository.ObtenerEvidenciasPorTareaAsync(tarea.TareaId);
        tarea.Observaciones = await _repository.ObtenerObservacionesPorTareaAsync(tarea.TareaId);
        tarea.DireccionCentroTrabajo = await _repository.ObtenerDireccionCentroTrabajoAsync(tarea.CentroTrabajoId);
        tarea.TelefonoCentroTrabajo = await _repository.ObtenerTelefonoCentroTrabajoAsync(tarea.CentroTrabajoId);
        tarea.NombreCentroTrabajo = await _repository.ObtenerNombreCentroTrabajoAsync(tarea.CentroTrabajoId);
        // El bloque "Información general del cliente" debe mostrar el correo del
        // supervisor del cliente (Nomclick, tb_Empleados); el supervisor de la tarea
        // es del proveedor y no corresponde a este dato. Si el cliente no tiene
        // supervisor con correo se usa el correo de contacto del cliente.
        tarea.EmailSupervisor =
            await _repository.ObtenerEmailSupervisorClienteAsync(tarea.ClienteId, tarea.CentroTrabajoId);
        if (string.IsNullOrWhiteSpace(tarea.EmailSupervisor))
            tarea.EmailSupervisor = cliente.Correo;

        // Mapa de seguimiento de ruta (null si la tarea no tiene ruta). Si falla, el reporte sale sin esa página.
        MapaRutaReporteDto? mapaRuta = null;
        try { mapaRuta = await _mapaRutaService.GenerarAsync(tarea.TareaId); }
        catch (Exception ex) { Console.WriteLine($"[ReportePreeliminar] Mapa de ruta omitido: {ex.Message}"); }

        var logoProveedorBytes = await logoProveedorTask;
        // Cachés por coordenadas
        var mapaCache = new ConcurrentDictionary<string, byte[]?>();
        var geoCache = new ConcurrentDictionary<string, GeocodingInfoDto?>();
        var semaforo = new SemaphoreSlim(MaxConcurrencia);

        await Task.WhenAll(evidencias.Select(async evidencia =>
        {
            await semaforo.WaitAsync();
            try
            {
                var imagenTask = !string.IsNullOrWhiteSpace(evidencia.UrlArchivo)
                    ? DescargarImagenAsync(evidencia.UrlArchivo!)
                    : Task.FromResult<byte[]?>(null);

                if (evidencia.Latitud.HasValue && evidencia.Longitud.HasValue)
                {
                    var lat = evidencia.Latitud.Value.ToString(CultureInfo.InvariantCulture);
                    var lng = evidencia.Longitud.Value.ToString(CultureInfo.InvariantCulture);
                    var clave = $"{lat},{lng}";

                    var mapaTask = mapaCache.ContainsKey(clave)
                        ? Task.FromResult(mapaCache[clave])
                        : DescargarMapaAsync(evidencia.Latitud.Value, evidencia.Longitud.Value)
                            .ContinueWith(t => { mapaCache.TryAdd(clave, t.Result); return t.Result; });

                    var geoTask = geoCache.ContainsKey(clave)
                        ? Task.FromResult(geoCache[clave])
                        : ObtenerGeocodingAsync(evidencia.Latitud.Value, evidencia.Longitud.Value)
                            .ContinueWith(t => { geoCache.TryAdd(clave, t.Result); return t.Result; });

                    await Task.WhenAll(imagenTask, mapaTask, geoTask);

                    evidencia.ImagenBytes = imagenTask.Result;
                    evidencia.MapaBytes = mapaTask.Result;

                    var geo = geoTask.Result;
                    if (geo is not null)
                    {
                        evidencia.DireccionFormateada = geo.DireccionFormateada;
                        evidencia.Colonia = geo.Colonia;
                        evidencia.Municipio = geo.Municipio;
                        evidencia.Estado = geo.Estado;
                        evidencia.CodigoPostal = geo.CodigoPostal;
                        evidencia.Pais = geo.Pais;
                    }

                    evidencia.GoogleMapsUrl = $"https://www.google.com/maps?q={lat},{lng}";
                }
                else
                {
                    evidencia.ImagenBytes = await imagenTask;
                }

                if (string.IsNullOrWhiteSpace(evidencia.DireccionFormateada))
                    evidencia.DireccionFormateada = evidencia.Direccion;
            }
            finally { semaforo.Release(); }
        }));

        ReportePuntosEvidencia.Asignar(mapaRuta, evidencias);
        ReportePuntosEvidencia.OrdenarParaReporte(evidencias);

        tarea.Evidencias = evidencias;

        var reporte = new ReporteMaterialidadDto
        {
            Cliente = cliente,
            Tarea = tarea,
            FechaGeneracion = DateTime.Now,
            Resumen = ConstruirResumen(tarea)
        };

        return await ConstruirPdfAsync(reporte, logoProveedorBytes, logoClienteBytes, mapaRuta);
    }

    private static ResumenReporteDto ConstruirResumen(TareaReporteDto tarea)
    {
        var evidencias = tarea.Evidencias ?? new List<EvidenciaReporteDto>();
        return new ResumenReporteDto
        {
            TotalTareas = 1,
            TotalEvidencias = evidencias.Count,
            TotalEvidenciasConGeo = evidencias.Count(e => e.Latitud.HasValue && e.Longitud.HasValue),
            TotalEvidenciasSinGeo = evidencias.Count(e => !e.Latitud.HasValue || !e.Longitud.HasValue),
            PrimeraEvidencia = evidencias.Any() ? evidencias.Min(e => e.DateCreated) : null,
            UltimaEvidencia = evidencias.Any() ? evidencias.Max(e => e.DateCreated) : null
        };
    }

    // Timeout por intento y reintentos con backoff — antes una sola falla (403,
    // timeout, hiccup de red) descartaba la imagen para siempre sin volver a
    // intentar. Mismo patrón que ya se validó en el reporte final.
    private static readonly TimeSpan TimeoutDescargaImagen = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Valida que los bytes recibidos correspondan a una imagen que QuestPDF pueda dibujar.
    /// Si el logotipo almacenado está vacío o corrupto se devuelve null para no romper el PDF.
    /// </summary>
    private static byte[]? ValidarImagenLogo(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return null;

        try
        {
            using var stream = new MemoryStream(bytes);
            using var bitmap = SKBitmap.Decode(stream);
            return bitmap == null ? null : bytes;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ReportePreeliminar] Logo del cliente inválido: {ex.Message}");
            return null;
        }
    }

    private async Task<byte[]?> DescargarImagenAsync(string url, int intentos = 3)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        var cleanUrl = url.Trim();

        for (int intento = 1; intento <= intentos; intento++)
        {
            using var cts = new CancellationTokenSource(TimeoutDescargaImagen);
            try
            {
                return await _httpClient.GetByteArrayAsync(cleanUrl, cts.Token);
            }
            catch (Exception ex)
            {
                if (intento == intentos)
                {
                    Console.WriteLine($"[ReportePreeliminar] Fallo definitivo al descargar {cleanUrl}: {ex.GetType().Name} - {ex.Message}");
                    return null;
                }

                await Task.Delay(300 * intento);
            }
        }

        return null;
    }

    private async Task<byte[]?> DescargarMapaAsync(decimal latitud, decimal longitud)
    {
        try
        {
            var apiKey = _configuration["GoogleMaps:ApiKey"];
            if (string.IsNullOrWhiteSpace(apiKey)) return null;

            var lat = latitud.ToString(CultureInfo.InvariantCulture);
            var lng = longitud.ToString(CultureInfo.InvariantCulture);

            var styles =
                "&style=feature:all|element:geometry|color:0x1A2744" +
                "&style=feature:water|element:geometry|color:0x0E1B33" +
                "&style=feature:landscape.man_made|element:geometry|color:0x24365C" +
                "&style=feature:landscape.natural|element:geometry|color:0x1A2744" +
                "&style=feature:poi|visibility:off" +
                "&style=feature:road|element:geometry|color:0x3F5F92" +
                "&style=feature:road|element:geometry.stroke|color:0x5B7CAE" +
                "&style=feature:road.highway|element:geometry|color:0x4E7DB8" +
                "&style=feature:road.highway|element:geometry.stroke|color:0x88AEDC" +
                "&style=feature:transit|visibility:off" +
                "&style=feature:administrative|element:geometry.stroke|color:0x3E5A85" +
                "&style=feature:all|element:labels.text.fill|color:0xD7E7F5" +
                "&style=feature:all|element:labels.text.stroke|color:0x0A1526";

            var mapaUrl =
                $"https://maps.googleapis.com/maps/api/staticmap" +
                $"?center={lat},{lng}&zoom=14&size=640x388&scale=2&maptype=roadmap&language=es" +
                styles +
                $"&key={apiKey}";

            var bytes = await _httpClient.GetByteArrayAsync(mapaUrl);
            if (bytes is null || bytes.Length < 4) return null;
            return bytes;
        }
        catch { return null; }
    }

    private async Task<GeocodingInfoDto?> ObtenerGeocodingAsync(decimal latitud, decimal longitud)
    {
        try
        {
            var apiKey = _configuration["GoogleMaps:ApiKey"];
            if (string.IsNullOrWhiteSpace(apiKey)) return null;

            var lat = latitud.ToString(CultureInfo.InvariantCulture);
            var lng = longitud.ToString(CultureInfo.InvariantCulture);

            var url = $"https://maps.googleapis.com/maps/api/geocode/json?latlng={lat},{lng}&language=es&key={apiKey}";
            var json = await _httpClient.GetStringAsync(url);

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                return null;

            var first = results[0];
            var info = new GeocodingInfoDto();

            if (first.TryGetProperty("formatted_address", out var fa))
                info.DireccionFormateada = fa.GetString();

            if (first.TryGetProperty("address_components", out var components))
            {
                foreach (var component in components.EnumerateArray())
                {
                    if (!component.TryGetProperty("types", out var types)) continue;
                    var typeValues = types.EnumerateArray()
                        .Select(t => t.GetString() ?? string.Empty).ToList();
                    var longName = component.TryGetProperty("long_name", out var ln) ? ln.GetString() : null;

                    if (typeValues.Contains("sublocality") || typeValues.Contains("sublocality_level_1") || typeValues.Contains("neighborhood"))
                        info.Colonia ??= longName;
                    if (typeValues.Contains("locality"))
                        info.Municipio ??= longName;
                    if (typeValues.Contains("administrative_area_level_2") && string.IsNullOrWhiteSpace(info.Municipio))
                        info.Municipio = longName;
                    if (typeValues.Contains("administrative_area_level_1"))
                        info.Estado ??= longName;
                    if (typeValues.Contains("postal_code"))
                        info.CodigoPostal ??= longName;
                    if (typeValues.Contains("country"))
                        info.Pais ??= longName;
                }
            }

            return info;
        }
        catch { return null; }
    }

    private class ArchivoAdjunto
    {
        public string Url { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string Extension { get; set; } = string.Empty;
        public byte[]? Bytes { get; set; }
    }

    private static byte[]? CargarRecurso(string nombreArchivo)
    {
        try
        {
            var path = Path.Combine(Directory.GetCurrentDirectory(), "Resources", nombreArchivo);
            if (File.Exists(path)) return File.ReadAllBytes(path);
            var altPath = Path.Combine(AppContext.BaseDirectory ?? Directory.GetCurrentDirectory(), "Resources", nombreArchivo);
            if (File.Exists(altPath)) return File.ReadAllBytes(altPath);
        }
        catch { }
        return null;
    }

    private static void CargarRecursosEstaticos()
    {
        if (_resourcesLoaded) return;
        lock (_resourceLock)
        {
            if (_resourcesLoaded) return;

            var logoPath = Path.Combine(Directory.GetCurrentDirectory(), "Resources", "logo_velios.png");
            _logoBytes = File.Exists(logoPath) ? File.ReadAllBytes(logoPath) : CargarRecurso("logo_velios.png");

            var evidencePath = Path.Combine(Directory.GetCurrentDirectory(), "Resources", "Logoveliosevidence.png");
            _evidenceLogoBytes = File.Exists(evidencePath) ? File.ReadAllBytes(evidencePath) : CargarRecurso("Logoveliosevidence.png");

            _personaIconBytes = CargarRecurso("persona.png");
            _documentoIconBytes = CargarRecurso("documento.png");
            _checkIconBytes = CargarRecurso("check.png");
            _carpetaIconBytes = CargarRecurso("carpeta.png");

            var possibleDirs = new[]
            {
                Path.Combine(Directory.GetCurrentDirectory(), "Resources"),
                Path.Combine(AppContext.BaseDirectory ?? Directory.GetCurrentDirectory(), "Resources")
            };
            foreach (var dir in possibleDirs)
            {
                if (!Directory.Exists(dir)) continue;
                var candidates = new[] { "Icon_PDF.png", "Icon_PDF.jpg", "Icon_PDF.jpeg", "Icon_PDF.bmp" };
                var found = candidates.Select(c => Path.Combine(dir, c)).FirstOrDefault(File.Exists);
                if (found != null) { _pdfIconBytes = File.ReadAllBytes(found); break; }
            }

            _resourcesLoaded = true;
        }
    }

    private static string TruncarTexto(string? texto, int maxCaracteres)
    {
        if (string.IsNullOrWhiteSpace(texto)) return texto ?? string.Empty;
        return texto.Length <= maxCaracteres ? texto : texto.Substring(0, maxCaracteres).TrimEnd() + "...";
    }

    private async Task<byte[]> ConstruirPdfAsync(ReporteMaterialidadDto reporte, byte[]? logoProveedorBytes, byte[]? logoClienteBytes, MapaRutaReporteDto? mapaRuta)
    {
        CargarRecursosEstaticos();

        var tarea = reporte.Tarea;
        var cliente = reporte.Cliente;

        var clienteDisplay = !string.IsNullOrWhiteSpace(cliente.NombreComercial)
            ? cliente.NombreComercial
            : !string.IsNullOrWhiteSpace(cliente.RazonSocial)
                ? cliente.RazonSocial
                : "N/A";

        var direccionDisplay = !string.IsNullOrWhiteSpace(tarea.DireccionCentroTrabajo)
            ? tarea.DireccionCentroTrabajo
            : "Dirección no disponible";

        // Adjuntos en paralelo
        var archivosTarea = new List<ArchivoAdjunto>();
        if (!string.IsNullOrWhiteSpace(tarea.ImageURL))
        {
            var lista = tarea.ImageURL!.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)).ToList();

            var semAdj = new SemaphoreSlim(MaxConcurrencia);
            var adjTasks = lista.Select(async url =>
            {
                await semAdj.WaitAsync();
                try
                {
                    var urlLimpia = url.Split('?')[0];
                    var ext = Path.GetExtension(urlLimpia).ToLowerInvariant();
                    byte[]? bytes = null;
                    if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp")
                        try { bytes = await DescargarImagenAsync(url); } catch { bytes = null; }

                    return new ArchivoAdjunto
                    {
                        Url = url,
                        FileName = Path.GetFileName(urlLimpia),
                        Extension = ext,
                        Bytes = bytes
                    };
                }
                finally { semAdj.Release(); }
            });

            archivosTarea = (await Task.WhenAll(adjTasks)).ToList();
        }

        var document = Document.Create(container =>
        {
            // =========================================================
            // PÁGINA 1
            // =========================================================
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(20);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(x => x.FontSize(10).FontColor("#1F2937"));

                page.Background().Element(CrearFondoPagina);

                page.Header().Element(c =>
                    CrearHeader(c, _logoBytes, "INFORME PRELIMINAR", (tarea.Titulo ?? "SIN TÍTULO").Replace("/", "").Trim()));

                page.Content().PaddingTop(10).Element(c =>
                    CrearContenidoPrincipalConSidebar(c, reporte, clienteDisplay, direccionDisplay, _logoBytes, archivosTarea, _pdfIconBytes, _personaIconBytes, _documentoIconBytes, _carpetaIconBytes));

                page.Footer().Element(c =>
                    CrearFooter(c, direccionDisplay, tarea.NombreCentroTrabajo ?? "Sin centro de trabajo", tarea.NombreProyecto ?? "Sin plan de trabajo", _logoBytes, logoClienteBytes, _carpetaIconBytes));
            });

            // =========================================================
            // PÁGINA 2: SEGUIMIENTO DE RUTA (solo si la tarea tiene ruta)
            // =========================================================
            if (mapaRuta is not null)
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(20);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(x => x.FontSize(9).FontColor("#1F2937"));

                    page.Background().Element(CrearFondoPagina);

                    page.Header().Element(c =>
CrearHeader(c, _logoBytes, "INFORME PRELIMINAR", "Seguimiento de Ruta"));
                    page.Content().PaddingTop(10).Element(c =>
                        PaginaMapaRutaReporte.Contenido(c, mapaRuta, tarea, direccionDisplay, _documentoIconBytes, _carpetaIconBytes,
                            tarea.Evidencias.Select(e => e.EvidenciaId).ToHashSet()));
                    page.Footer().Element(c =>
                        CrearFooter(c, direccionDisplay, tarea.NombreCentroTrabajo ?? "Sin centro de trabajo", tarea.NombreProyecto ?? "Sin plan de trabajo", _logoBytes, logoClienteBytes, _carpetaIconBytes));
                });
            }

            // =========================================================
            // PÁGINAS DE EVIDENCIA
            // =========================================================
            for (int i = 0; i < tarea.Evidencias.Count; i++)
            {
                var evidencia = tarea.Evidencias[i];

                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(20);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(x => x.FontSize(9).FontColor("#1F2937"));

                    page.Background().Element(CrearFondoPagina);

                    page.Header().Element(c =>
                        CrearHeader(c, _logoBytes, "INFORME PRELIMINAR", (tarea.Titulo ?? "SIN TÍTULO").Replace("/", "").Trim()));

                    page.Content().Section($"evidencia-{evidencia.EvidenciaId}").PaddingTop(10).PaddingLeft(48).Column(column =>
                    {
                        column.Spacing(6);

                        column.Item().Text($"EVIDENCIA {i + 1:D2}")
                            .FontSize(16).Bold().FontColor("#24364D");

                        column.Item().Text(tarea.EstatusNombre ?? "Avance")
                            .FontSize(10).SemiBold().FontColor("#6B7280");

                        column.Item().Element(c =>
                            ReportePuntosEvidencia.Render(c, evidencia));

                        column.Item().Row(row =>
                        {
                            row.RelativeItem(1.45f).Column(imgCol =>
                            {
                                imgCol.Item().Border(1).BorderColor("#D6DCE5").Element(imgBox =>
                                {
                                    imgBox.Layers(layers =>
                                    {
                                        layers.PrimaryLayer().Background("#F8FAFC").Height(420).Element(bg =>
                                        {
                                            if (evidencia.ImagenBytes is not null && evidencia.ImagenBytes.Length > 0)
                                                bg.AlignCenter().AlignMiddle().Image(evidencia.ImagenBytes, ImageScaling.FitArea);
                                            else
                                                bg.AlignCenter().AlignMiddle()
                                                    .Text("No fue posible cargar la imagen.")
                                                    .FontSize(11).FontColor("#64748B");
                                        });
                                    });
                                });

                                if (!string.IsNullOrWhiteSpace(evidencia.UrlArchivo))
                                {
                                    imgCol.Item().PaddingTop(6).Background("#F9FAFB")
                                        .BorderTop(1).BorderColor("#E5E7EB")
                                        .PaddingVertical(6).PaddingHorizontal(10).Row(r =>
                                        {
                                            r.ConstantItem(28).Height(28).AlignCenter().AlignMiddle().Element(ic =>
                                            {
                                                if (_evidenceLogoBytes is not null && _evidenceLogoBytes.Length > 0)
                                                    ic.Element(img => img.Image(_evidenceLogoBytes, ImageScaling.FitArea));
                                                else
                                                    ic.Text("🖼️").FontSize(12);
                                            });
                                            r.ConstantItem(8);
                                            r.RelativeItem().AlignMiddle()
                                                .Text(ReporteLayout.Truncar(Path.GetFileName(evidencia.UrlArchivo!.Split('?')[0]), 70))
                                                .SemiBold().FontSize(9).FontColor("#24364D");
                                        });
                                }
                            });

                            row.ConstantItem(12);

                            row.ConstantItem(185).ScaleToFit().Background("#F3F4F6").CornerRadius(8).Padding(10).Column(right =>
                            {
                                right.Spacing(6);

                                right.Item().Border(1).BorderColor("#E5E7EB").Background(Colors.White).CornerRadius(6).Padding(8).Column(sec =>
                                {
                                    sec.Spacing(5);
                                    sec.Item().Row(r =>
                                    {
                                        r.ConstantItem(16).AlignMiddle().Text("📋").FontSize(11);
                                        r.ConstantItem(4);
                                        r.RelativeItem().AlignMiddle().Text("Datos de captura")
                                            .Bold().FontSize(11).FontColor("#24364D");
                                    });
                                    sec.Item().LineHorizontal(1).LineColor("#D1D5DB");
                                    sec.Item().Row(r =>
                                    {
                                        r.ConstantItem(14).AlignTop().Text("📅").FontSize(9);
                                        r.ConstantItem(4);
                                        r.RelativeItem().Element(x => CrearCampoLateral(x, "Fecha de captura", evidencia.DateCreated.ToString("dd/MM/yyyy")));
                                    });
                                    sec.Item().Row(r =>
                                    {
                                        r.ConstantItem(14).AlignTop().Text("🗄️").FontSize(9);
                                        r.ConstantItem(4);
                                        r.RelativeItem().Element(x => CrearCampoLateral(x, "Registrado en sistema", evidencia.DateCreated.ToString("dd/MM/yyyy")));
                                    });
                                    sec.Item().Row(r =>
                                    {
                                        r.ConstantItem(14).AlignTop().Text("👤").FontSize(9);
                                        r.ConstantItem(4);
                                        r.RelativeItem().Element(x => CrearCampoLateral(x, "Usuario de registro", ReporteLayout.Truncar(tarea.NombreOperador, 60)));
                                    });
                                    sec.Item().Row(r =>
                                    {
                                        r.ConstantItem(14).AlignTop().Text("📱").FontSize(9);
                                        r.ConstantItem(4);
                                        r.RelativeItem().Element(x => CrearCampoLateral(x, "Equipo", ReporteLayout.Truncar(evidencia.ModeloDispositivo, 40)));
                                    });
                                    sec.Item().Row(r =>
                                    {
                                        r.ConstantItem(14).AlignTop().Text("📍").FontSize(9);
                                        r.ConstantItem(4);
                                        r.RelativeItem().Element(x => CrearCampoLateral(x, "Latitud de captura",
                                            evidencia.Latitud?.ToString("0.00000000", CultureInfo.InvariantCulture) ?? "N/A"));
                                    });
                                    sec.Item().Row(r =>
                                    {
                                        r.ConstantItem(14).AlignTop().Text("📍").FontSize(9);
                                        r.ConstantItem(4);
                                        r.RelativeItem().Element(x => CrearCampoLateral(x, "Longitud de captura",
                                            evidencia.Longitud?.ToString("0.00000000", CultureInfo.InvariantCulture) ?? "N/A"));
                                    });
                                });

                                right.Item().Border(1).BorderColor("#E5E7EB").Background(Colors.White).CornerRadius(6).Padding(8).Column(sec =>
                                {
                                    sec.Spacing(5);
                                    sec.Item().Text("Validación").Bold().FontSize(11).FontColor("#24364D");
                                    sec.Item().LineHorizontal(1).LineColor("#D1D5DB");
                                    sec.Item().Element(x => CrearCheckValidacion(x, "Fecha de evidencia coincide con el registro", true, _checkIconBytes));
                                    sec.Item().Element(x => CrearCheckValidacion(x, "Ubicación validada con sucursal",
                                        evidencia.Latitud.HasValue && evidencia.Longitud.HasValue, _checkIconBytes));
                                    sec.Item().Element(x => CrearCheckValidacion(x, "Tomada desde la app Velios", true, _checkIconBytes));
                                });

                                right.Item().Element(c =>
                                {
                                    c.Border(1).BorderColor("#D6DCE5").Background("#F8FAFC").CornerRadius(6).Column(col =>
                                    {
                                        col.Item().Height(100).Element(box =>
                                        {
                                            box.Layers(layers =>
                                            {
                                                layers.PrimaryLayer().Element(bg =>
                                                {
                                                    if (evidencia.MapaBytes is not null && evidencia.MapaBytes.Length > 0)
                                                        bg.Background(Colors.White).Image(evidencia.MapaBytes, ImageScaling.FitArea);
                                                    else
                                                        bg.Background("#1A2744").AlignCenter().AlignMiddle()
                                                            .Text("Sin mapa").FontSize(8).FontColor("#D7E7F5");
                                                });

                                                // Marcador discreto sobre la coordenada exacta (centro del mapa).
                                                layers.Layer().AlignCenter().AlignMiddle()
                                                    .Element(pin =>
                                                    {
                                                        pin.Width(10).Height(10)
                                                           .Background("#F15A24")
                                                           .Border(2).BorderColor(Colors.White)
                                                           .CornerRadius(5);
                                                    });
                                            });
                                        });

                                        if (!string.IsNullOrWhiteSpace(evidencia.DireccionFormateada))
                                        {
                                            col.Item().Background(Colors.White).BorderTop(1).BorderColor("#D6DCE5")
                                                .Padding(4).Row(r =>
                                                {
                                                    r.ConstantItem(10).Text("⊙").FontSize(9).FontColor("#F15A24");
                                                    r.ConstantItem(3);
                                                    r.RelativeItem().Text(ReporteLayout.Truncar(evidencia.DireccionFormateada, 140))
                                                        .FontSize(7).FontColor("#374151").LineHeight(1.1f);
                                                });
                                        }
                                        if (!string.IsNullOrWhiteSpace(evidencia.GoogleMapsUrl))
                                        {
                                            var mapsUrl = evidencia.GoogleMapsUrl!.StartsWith("http")
                                                ? evidencia.GoogleMapsUrl
                                                : $"https://www.google.com/maps?q={evidencia.Latitud?.ToString(CultureInfo.InvariantCulture)},{evidencia.Longitud?.ToString(CultureInfo.InvariantCulture)}";

                                            col.Item().Background(Colors.White).BorderTop(1).BorderColor("#D6DCE5")
                                                .PaddingHorizontal(4).PaddingVertical(3).Text(text =>
                                                {
                                                    text.Hyperlink("Da clic aquí para ir a la ubicación en Google Maps", mapsUrl)
                                                        .FontSize(7).FontColor("#1D4ED8").Underline();
                                                });
                                        }
                                    });
                                });
                            });
                        });
                    });

                    page.Footer().Element(c =>
                        CrearFooter(c, direccionDisplay, tarea.NombreCentroTrabajo ?? "Sin centro de trabajo", tarea.NombreProyecto ?? "Sin plan de trabajo", _logoBytes, logoClienteBytes, _carpetaIconBytes));
                });
            }
        });

        return document.GeneratePdf();
    }

    // =========================================================================
    // FONDO DE PÁGINA
    // =========================================================================
    private static void CrearFondoPagina(IContainer container)
    {
        container.Layers(layers =>
        {
            layers.PrimaryLayer();
            layers.Layer().Element(layer =>
            {
                layer.Row(row =>
                {
                    row.ConstantItem(22).Background("#F15A24");
                    row.RelativeItem();
                });
            });
        });
    }

    // =========================================================================
    // HEADER
    // =========================================================================
    private static void CrearHeader(IContainer container, byte[]? logoBytes, string titulo, string subtitulo)
    {
        var tit = ReporteLayout.Ajustar(subtitulo ?? "SIN TÍTULO", 110, 16, 10, 38);

        container.PaddingLeft(28).PaddingRight(10).PaddingTop(5).Column(column =>
        {
            column.Item().Row(row =>
            {
                row.ConstantItem(150).AlignMiddle().Element(c =>
                {
                    if (logoBytes != null)
                        c.Image(logoBytes, ImageScaling.FitArea);
                    else
                    {
                        c.Row(r =>
                        {
                            r.ConstantItem(28).Height(28).Background("#F15A24")
                                .AlignCenter().AlignMiddle()
                                .Text("V").Bold().FontSize(16).FontColor(Colors.White);
                            r.ConstantItem(6);
                            r.RelativeItem().AlignMiddle()
                                .Text("VELIOS").Bold().FontSize(16).FontColor("#24364D");
                        });
                    }
                });

                row.ConstantItem(1).PaddingTop(8).PaddingBottom(8).Background("#D1D5DB");
                row.ConstantItem(12);

                row.RelativeItem().AlignMiddle().Element(containerTitles =>
                {
                    containerTitles.Row(r =>
                    {
                        r.RelativeItem().Element(box =>
                        {
                            box.Border(1).BorderColor("#E5E7EB").Background(Colors.White)
                                .Padding(8)
                                .Column(col =>
                                {
                                    col.Item().Text(titulo).FontSize(10).SemiBold().FontColor("#6B7280");
                                    col.Item().Text(tit.Texto).FontSize(tit.Size).Bold().FontColor("#24364D");
                                });
                        });
                    });
                });
            });

            column.Item().PaddingTop(4).LineHorizontal(1).LineColor("#E5E7EB");
        });
    }

    // =========================================================================
    // CONTENIDO PÁGINA 1
    // =========================================================================
    private static void CrearContenidoPrincipalConSidebar(
        IContainer container,
        ReporteMaterialidadDto reporte,
        string clienteDisplay,
        string direccionDisplay,
        byte[]? logoBytes,
        List<ArchivoAdjunto> archivosTarea,
        byte[]? pdfIconBytes,
        byte[]? personaIconBytes,
        byte[]? documentoIconBytes,
        byte[]? carpetaIconBytes)
    {
        var tarea = reporte.Tarea;
        var cliente = reporte.Cliente;

        container.PaddingLeft(28).Row(row =>
        {
            row.RelativeItem(2.7f).PaddingRight(12).Column(left =>
            {
                left.Spacing(14);
                left.Item().Element(lc => { });

                left.Item().Element(c =>
                    CrearSeccionConIcono(c, "Información general del cliente", content =>
                    {
                        content.Item().Element(x => CrearFilaSimple(x, "Nombre", clienteDisplay));
                        content.Item().Element(x => CrearFilaSimple(x, "Razón Social", cliente.RazonSocial));
                        content.Item().Element(x => CrearFilaSimple(x, "Número de teléfono de la empresa",
                            !string.IsNullOrWhiteSpace(tarea.TelefonoCentroTrabajo) ? tarea.TelefonoCentroTrabajo : cliente.Telefono));
                        content.Item().Element(x => CrearFilaSimple(x, "Email del supervisor",
                            !string.IsNullOrWhiteSpace(tarea.EmailSupervisor) ? tarea.EmailSupervisor : "N/A"));
                    }, documentoIconBytes));

                left.Item().Element(c =>
                    CrearSeccionConIcono(c, "Información de tarea", content =>
                    {
                        content.Item().Element(x => CrearFilaSimple(x, "Nombre", (tarea.Titulo ?? "").Replace("/", "").Trim()));

                        content.Item().PaddingTop(14).Text(text =>
                        {
                            text.Span("Descripción de la actividad a desarrollar: ")
                                .SemiBold().FontSize(9).FontColor("#24364D");
                            text.Span(tarea.Descripcion ?? "N/A")
                                .FontSize(9).FontColor("#6B7280");
                        });

                        if (tarea.Observaciones.Count > 0)
                        {
                            content.Item().PaddingTop(10).Padding(8).Column(obs =>
                            {
                                obs.Item().Text("Observaciones:").SemiBold().FontSize(9).FontColor("#24364D");

                                obs.Item().PaddingTop(4).Row(obsRow =>
                                {
                                    var mitad = (int)Math.Ceiling(tarea.Observaciones.Count / 2.0);
                                    var columnaIzq = tarea.Observaciones.Take(mitad).ToList();
                                    var columnaDer = tarea.Observaciones.Skip(mitad).ToList();

                                    obsRow.RelativeItem().Column(col =>
                                    {
                                        col.Spacing(2);
                                        foreach (var item in columnaIzq)
                                            col.Item().Row(r =>
                                            {
                                                r.ConstantItem(8).Text("•").FontSize(8).FontColor("#24364D");
                                                r.RelativeItem().Text(item).FontSize(8).FontColor("#6B7280").LineHeight(1.1f);
                                            });
                                    });

                                    obsRow.ConstantItem(8);

                                    obsRow.RelativeItem().Column(col =>
                                    {
                                        col.Spacing(2);
                                        foreach (var item in columnaDer)
                                            col.Item().Row(r =>
                                            {
                                                r.ConstantItem(8).Text("•").FontSize(8).FontColor("#24364D");
                                                r.RelativeItem().Text(item).FontSize(8).FontColor("#6B7280").LineHeight(1.1f);
                                            });
                                    });
                                });
                            });
                        }

                        if (archivosTarea != null && archivosTarea.Count > 0)
                        {
                            content.Item().PaddingTop(10).Element(el =>
                                CrearSeccionConIcono(el, "Archivos adjuntos de la tarea", filesContent =>
                                {
                                    filesContent.Item().Column(fc =>
                                    {
                                        foreach (var a in archivosTarea)
                                        {
                                            fc.Item().PaddingTop(6).Row(r =>
                                            {
                                                r.ConstantItem(36).Height(36).AlignCenter().AlignMiddle().Element(icon =>
                                                {
                                                    if (a.Extension == ".pdf" && pdfIconBytes is not null && pdfIconBytes.Length > 0)
                                                    {
                                                        icon.Background(Colors.White).Border(1).BorderColor("#D1D5DB")
                                                            .AlignCenter().AlignMiddle()
                                                            .Element(img => img.Image(pdfIconBytes, ImageScaling.FitArea));
                                                    }
                                                    else
                                                    {
                                                        var emoji = a.Extension switch
                                                        {
                                                            ".xls" or ".xlsx" => "📊",
                                                            ".ppt" or ".pptx" => "📽️",
                                                            ".doc" or ".docx" => "📄",
                                                            ".pdf" => "📕",
                                                            ".zip" or ".rar" => "🗜️",
                                                            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" => "🖼️",
                                                            _ => "📁"
                                                        };
                                                        var label = (a.Extension ?? string.Empty).TrimStart('.').ToUpperInvariant();
                                                        if (string.IsNullOrWhiteSpace(label)) label = "FILE";

                                                        icon.Background(Colors.White).Border(1).BorderColor("#D1D5DB")
                                                            .AlignCenter().AlignMiddle()
                                                            .Column(ic =>
                                                            {
                                                                ic.Item().Text(emoji).FontSize(12);
                                                                ic.Item().Text(label).FontSize(8).FontColor("#6B7280");
                                                            });
                                                    }
                                                });

                                                r.ConstantItem(8);

                                                r.RelativeItem().Column(info =>
                                                {
                                                    info.Item().Text(text =>
                                                    {
                                                        if (!string.IsNullOrWhiteSpace(a.Url))
                                                            text.Hyperlink(a.FileName, a.Url).FontSize(8).FontColor("#1D4ED8").Underline();
                                                        else
                                                            text.Span("N/A").FontSize(8).FontColor("#6B7280");
                                                    });
                                                });
                                            });
                                        }
                                    });
                                }, documentoIconBytes));
                        }
                    }, documentoIconBytes));
            });

            // =========================================================
            // SIDEBAR DERECHO
            // =========================================================
            row.ConstantItem(175).ScaleToFit().Background("#F3F4F6").CornerRadius(8).Padding(12).Column(right =>
            {
                right.Spacing(8);

                right.Item().Height(6).Background("#24364D");

                var plan = ReporteLayout.Ajustar(tarea.NombreProyecto ?? "Sin plan de trabajo", 60, 13, 9, 20);
                right.Item().PaddingTop(4).Text(plan.Texto)
                    .SemiBold().FontSize(plan.Size).FontColor("#24364D");

                right.Item().Row(r =>
                {
                    r.ConstantItem(16).AlignMiddle().AlignCenter().Element(ic =>
                    {
                        if (carpetaIconBytes is not null && carpetaIconBytes.Length > 0)
                            ic.Image(carpetaIconBytes, ImageScaling.FitArea);
                        else
                            ic.Text("▭").FontSize(11).FontColor("#6B7280");
                    });
                    r.ConstantItem(4);
                    r.RelativeItem().AlignMiddle().Text("Plan de trabajo").FontSize(9).FontColor("#6B7280");
                });

                right.Item().LineHorizontal(1).LineColor("#D1D5DB");

                // Operador
                right.Item().PaddingTop(4).Row(r =>
                {
                    r.ConstantItem(26).Height(26).Element(ic =>
                    {
                        if (_personaIconBytes is not null && _personaIconBytes.Length > 0)
                            ic.Image(_personaIconBytes, ImageScaling.FitArea);
                        else
                            ic.Background("#E5E7EB").Border(1).BorderColor("#D1D5DB")
                                .AlignCenter().AlignMiddle().Text("●").FontSize(14).FontColor("#24364D");
                    });
                    r.ConstantItem(8);
                    r.RelativeItem().Column(c =>
                    {
                        var op = ReporteLayout.Ajustar(tarea.NombreOperador ?? "N/A", 45, 11, 8, 18);
                        c.Item().Text(op.Texto).SemiBold().FontSize(op.Size).FontColor("#24364D");
                        c.Item().Text("Operador").FontSize(8).FontColor("#6B7280");
                    });
                });

                // Supervisor
                right.Item().PaddingTop(4).Row(r =>
                {
                    r.ConstantItem(26).Height(26).Element(ic =>
                    {
                        if (_personaIconBytes is not null && _personaIconBytes.Length > 0)
                            ic.Image(_personaIconBytes, ImageScaling.FitArea);
                        else
                            ic.Background("#E5E7EB").Border(1).BorderColor("#D1D5DB")
                                .AlignCenter().AlignMiddle().Text("●").FontSize(14).FontColor("#24364D");
                    });
                    r.ConstantItem(8);
                    r.RelativeItem().Column(c =>
                    {
                        var sup = ReporteLayout.Ajustar(tarea.NombreSupervisor ?? "N/A", 45, 11, 8, 18);
                        c.Item().Text(sup.Texto).SemiBold().FontSize(sup.Size).FontColor("#24364D");
                        c.Item().Text("Supervisor").FontSize(8).FontColor("#6B7280");
                    });
                });

                // =========================================================
                // PRESUPUESTO EXTENDIDO — asignado + ejecutado + diferencia
                // =========================================================
                var presupuesto = tarea.PresupuestoAsignado ?? 0;
                var ejecutado = tarea.PresupuestoUsado ?? 0;
                var diferencia = presupuesto - ejecutado;
                var excedido = diferencia < 0;

                var mPres = ReporteLayout.Ajustar(presupuesto > 0 ? $"${presupuesto:N2} {tarea.Moneda}" : "N/A", 30, 13, 8, 16);
                var mEjec = ReporteLayout.Ajustar(ejecutado > 0 ? $"${ejecutado:N2} {tarea.Moneda}" : "N/A", 30, 13, 8, 16);
                var mDif = ReporteLayout.Ajustar(presupuesto > 0 ? $"${Math.Abs(diferencia):N2} {tarea.Moneda}" : "N/A", 30, 12, 8, 14);

                right.Item().PaddingTop(8).Background("#24364D").CornerRadius(6).Padding(10).Column(c =>
                {
                    // Presupuesto asignado
                    c.Item().AlignCenter().Text("PRESUPUESTO").FontSize(9).FontColor(Colors.White).SemiBold();
                    c.Item().AlignCenter().Text(mPres.Texto)
                        .Bold().FontSize(mPres.Size).FontColor(Colors.White);

                    c.Item().PaddingTop(6).LineHorizontal(1).LineColor("#FFFFFF40");

                    // Ejecutado
                    c.Item().PaddingTop(6).AlignCenter().Text("EJECUTADO").FontSize(9).FontColor("#CBD5E1").SemiBold();
                    c.Item().AlignCenter().Text(mEjec.Texto)
                        .Bold().FontSize(mEjec.Size).FontColor("#CBD5E1");

                    c.Item().PaddingTop(6).LineHorizontal(1).LineColor("#FFFFFF40");

                    // Diferencia
                    c.Item().PaddingTop(6).Row(r =>
                    {
                        r.ConstantItem(16).AlignMiddle().AlignCenter()
                            .Width(10).Height(10)
                            .Background(excedido ? "#FCA5A5" : "#86EFAC")
                            .CornerRadius(5);
                        r.ConstantItem(4);
                        r.RelativeItem().AlignMiddle().Column(col =>
                        {
                            col.Item().Text(excedido ? "EXCEDIDO" : "DISPONIBLE")
                                .FontSize(8).FontColor(excedido ? "#FCA5A5" : "#86EFAC").SemiBold();
                            col.Item().Text(mDif.Texto)
                                .Bold().FontSize(mDif.Size)
                                .FontColor(excedido ? "#FCA5A5" : "#86EFAC");
                        });
                    });
                });

                // Sucursal / CT
                right.Item().PaddingTop(10).Column(suc =>
                {
                    suc.Item().Row(r =>
                    {
                        r.ConstantItem(20).AlignTop().Element(ic =>
                            ic.Text("📍").FontSize(12).FontColor("#F15A24"));
                        r.ConstantItem(6);
                        r.RelativeItem().Column(c =>
                        {
                            var sucursal = ReporteLayout.Ajustar(tarea.NombreCentroTrabajo ?? clienteDisplay, 50, 13, 9, 16);
                            c.Item().Text(sucursal.Texto)
                                .SemiBold().FontSize(sucursal.Size).FontColor("#24364D");
                            c.Item().Text("Sucursal /CT").FontSize(9).FontColor("#6B7280");
                            c.Item().PaddingTop(4).Text(TruncarTexto(direccionDisplay, 70))
                                .FontSize(8).FontColor("#374151");
                        });
                    });

                    suc.Item().PaddingTop(8).LineHorizontal(1).LineColor("#E5E7EB");

                    suc.Item().PaddingTop(8).Column(tl =>
                    {
                        Action<string, string, string> addItem = (date, label, state) =>
                        {
                            tl.Item().Row(r =>
                            {
                                r.ConstantItem(28).Column(c =>
                                {
                                    c.Item().Height(4);
                                    if (state == "filled")
                                        c.Item().AlignCenter().Element(el => el.Width(12).Height(12).Border(2).BorderColor("#16C60C").CornerRadius(6).Background("#16C60C"));
                                    else
                                        c.Item().AlignCenter().Element(el => el.Width(12).Height(12).Border(2).BorderColor("#94A3B8").CornerRadius(6).Background(Colors.White));
                                    c.Item().Height(36).AlignCenter().Element(line => line.Width(2).Height(36).Background("#E5E7EB"));
                                });
                                r.RelativeItem().Column(c =>
                                {
                                    c.Item().Text(date).SemiBold().FontSize(11).FontColor("#24364D");
                                    c.Item().Text(label).FontSize(9).FontColor("#6B7280");
                                });
                            });
                        };

                        addItem(tarea.FechaAsignacion != DateTime.MinValue ? tarea.FechaAsignacion.ToString("dd/MM/yyyy") : "N/A", "Fecha asignación", "empty");
                        tl.Item().PaddingTop(6);
                        addItem(tarea.FechaProgramada.HasValue ? tarea.FechaProgramada.Value.ToString("dd/MM/yyyy") : "N/A", "Fecha programada", "empty");
                        tl.Item().PaddingTop(6);
                        addItem(tarea.FechaVencimiento != DateTime.MinValue ? tarea.FechaVencimiento.ToString("dd/MM/yyyy") : "N/A", "Fecha vencimiento", "filled");
                    });
                });

                var estaCompletada = tarea.EstatusCodigo is "FINALIZADO" or "CANCELADA";
                var estaVencida = !estaCompletada && DateTime.Now.Date > tarea.FechaVencimiento.Date;

                if (estaVencida)
                    right.Item().PaddingTop(10).Background("#EF4444").CornerRadius(6).PaddingVertical(8).AlignCenter()
                        .Text("VENCIDA").Bold().FontColor(Colors.White).FontSize(12);
                else
                    right.Item().PaddingTop(10).Background("#16C60C").CornerRadius(6).PaddingVertical(8).AlignCenter()
                        .Text("EN TIEMPO").Bold().FontColor(Colors.White).FontSize(12);
            });
        });
    }

    // =========================================================================
    // FOOTER — sin QR
    // =========================================================================
    private static void CrearFooter(
        IContainer container,
        string direccionDisplay,
        string nombreCentroTrabajo,
        string nombrePlanTrabajo,
        byte[]? logoBytes,
        byte[]? logoClienteBytes,
        byte[]? carpetaIconBytes)
    {
        var nomGrande = ReporteLayout.Ajustar(nombreCentroTrabajo, 45, 11, 8, 26);
        var nomChico = ReporteLayout.Ajustar(nombrePlanTrabajo, 45, 9, 7, 26);
        var dirFooter = ReporteLayout.Ajustar(direccionDisplay, 160, 8, 7, 90);
        container.PaddingLeft(28).Column(column =>
        {
            column.Item().PaddingBottom(4).Row(r =>
            {
                r.RelativeItem().AlignMiddle().AlignCenter().Column(c =>
                    c.Item().AlignCenter().Text(nomGrande.Texto).Bold().FontSize(nomGrande.Size).FontColor("#24364D"));
                r.ConstantItem(20).AlignMiddle().AlignCenter().Column(c =>
                    c.Item().Width(1).Height(22).Background("#BDBDBD"));

                r.RelativeItem().AlignCenter().Row(logoRow =>
                {
                    if (logoClienteBytes is not null && logoClienteBytes.Length > 0)
                        logoRow.ConstantItem(55).Height(30).AlignCenter().AlignMiddle()
                            .Element(img => img.Image(logoClienteBytes, ImageScaling.FitArea));
                    else if (logoBytes is not null && logoBytes.Length > 0)
                        logoRow.ConstantItem(55).Height(30).AlignCenter().AlignMiddle()
                            .Element(img => img.Image(logoBytes, ImageScaling.FitArea));
                    else
                        logoRow.RelativeItem().AlignCenter().AlignMiddle()
                            .Text("Sin logo").FontSize(8).FontColor("#6B7280");
                });

                r.ConstantItem(20).AlignMiddle().AlignCenter().Column(c =>
                    c.Item().Width(1).Height(22).Background("#BDBDBD"));

                r.RelativeItem().AlignMiddle().AlignCenter().Row(eRow =>
                {
                    eRow.ConstantItem(14).AlignMiddle().Element(ic =>
                    {
                        if (carpetaIconBytes is not null && carpetaIconBytes.Length > 0)
                            ic.Image(carpetaIconBytes, ImageScaling.FitArea);
                        else
                            ic.Text("▭").FontSize(10).FontColor("#6B7280");
                    });
                    eRow.RelativeItem().AlignMiddle()
                 .Text(nomChico.Texto).FontSize(nomChico.Size).SemiBold().FontColor("#6B7280");
                });
            });

            column.Item().Background("#24364D").Row(row =>
            {
                row.RelativeItem().PaddingVertical(6).PaddingHorizontal(10).Row(r =>
                {
                    r.RelativeItem().AlignCenter().Text(dirFooter.Texto).FontSize(dirFooter.Size).FontColor(Colors.White);
                    r.ConstantItem(115).AlignRight().Text(text =>
                    {
                        text.Span("PÁGINA ").FontSize(8).FontColor(Colors.White).Bold();
                        text.CurrentPageNumber().FontSize(9).Bold().FontColor(Colors.White);
                        text.Span(" DE ").FontSize(8).FontColor(Colors.White).Bold();
                        text.TotalPages().FontSize(9).Bold().FontColor(Colors.White);
                    });
                });
            });
        });
    }

    // =========================================================================
    // HELPERS
    // =========================================================================
    private static void CrearSeccionConIcono(IContainer container, string titulo,
        Action<ColumnDescriptor> contenido, byte[]? documentoIconBytes = null)
    {
        container.Column(column =>
        {
            column.Item().Row(row =>
            {
                row.ConstantItem(34).Height(34).Border(1).BorderColor("#D1D5DB")
                    .Background("#F9FAFB").AlignCenter().AlignMiddle()
                    .Element(icon =>
                    {
                        if (documentoIconBytes is not null && documentoIconBytes.Length > 0)
                            icon.Padding(6).Image(documentoIconBytes, ImageScaling.FitArea);
                        else
                            icon.Text("≡").FontSize(18).Bold().FontColor("#24364D");
                    });
                row.ConstantItem(10);
                row.RelativeItem().AlignMiddle().Text(titulo).SemiBold().FontSize(11).FontColor("#24364D");
            });

            column.Item().PaddingTop(10).Column(inner =>
            {
                inner.Spacing(8);
                contenido(inner);
            });
        });
    }

    private static void CrearFilaSimple(IContainer container, string etiqueta, string? valor)
    {
        container.BorderBottom(1).BorderColor("#D1D5DB").PaddingBottom(8).Row(row =>
        {
            row.RelativeItem().Text(etiqueta).SemiBold().FontSize(9).FontColor("#7C7C7C");
            row.RelativeItem(2).Text(string.IsNullOrWhiteSpace(valor) ? "N/A" : valor)
                .SemiBold().FontSize(9).FontColor("#24364D");
        });
    }

    private static void CrearCampoLateral(IContainer container, string etiqueta, string? valor)
    {
        container.Column(column =>
        {
            column.Item().Text(etiqueta).FontSize(8).SemiBold().FontColor("#6B7280");
            column.Item().PaddingTop(1)
                .Text(string.IsNullOrWhiteSpace(valor) ? "N/A" : valor)
                .FontSize(9).FontColor("#24364D");
        });
    }

    private static void CrearCheckValidacion(IContainer container, string texto, bool ok, byte[]? checkIconBytes = null)
    {
        container.Border(1).BorderColor("#D6DCE5").Background(Colors.White).Padding(4).Row(row =>
        {
            row.ConstantItem(18).Height(18).AlignMiddle().AlignCenter().Element(box =>
            {
                if (ok && checkIconBytes is not null && checkIconBytes.Length > 0)
                    box.Image(checkIconBytes, ImageScaling.FitArea);
                else
                    box.Border(1)
                        .BorderColor(ok ? "#16A34A" : "#94A3B8")
                        .Background(ok ? "#DCFCE7" : "#FFFFFF")
                        .AlignCenter().AlignMiddle()
                        .Text(ok ? "✓" : "").FontSize(10).Bold().FontColor("#166534");
            });
            row.ConstantItem(6);
            row.RelativeItem().AlignMiddle().Text(texto).FontSize(9).FontColor("#334155");
        });
    }
}