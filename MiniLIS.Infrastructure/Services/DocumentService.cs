using Microsoft.EntityFrameworkCore;
using MiniLIS.Application.Interfaces;
using MiniLIS.Domain.Entities;
using MiniLIS.Domain.Identity;
using MiniLIS.Infrastructure.Persistence;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace MiniLIS.Infrastructure.Services
{
    public class DocumentService : IDocumentService
    {
        private readonly ApplicationDbContext _db;
        private readonly IMasterDataService _masterService;
        private readonly ILocalTimeService _localTimeService;
        private readonly IPatientService _patientService;

        public DocumentService(ApplicationDbContext db, IMasterDataService masterService, ILocalTimeService localTimeService, IPatientService patientService)
        {
            _db = db;
            _masterService = masterService;
            _localTimeService = localTimeService;
            _patientService = patientService;
            QuestPDF.Settings.License = LicenseType.Community;
        }

        /// <summary>Los motivos del rechazo o la salvedad, una línea por motivo. Se prefiere
        /// el texto de ReceptionCaveatForReport, que es el que el laboratorio redactó para el
        /// informe; si está vacío (filas antiguas, o se borró) se cae a los motivos marcados,
        /// que siempre están. Antes, con el texto vacío, el apartado salía sin la causa.</summary>
        private static List<string> ReceptionIssueLines(Sample? sample)
        {
            if (sample == null) return new List<string>();

            if (!string.IsNullOrWhiteSpace(sample.ReceptionCaveatForReport))
                return SplitLines(sample.ReceptionCaveatForReport!).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();

            return sample.ReceptionIssueDescriptions;
        }

        /// <summary>Parte un texto guardado en líneas. Los campos del informe son áreas
        /// multilínea, así que llegan con los saltos que ponga cada navegador.</summary>
        private static List<string> SplitLines(string text)
            => text.Replace("\r\n", "\n")
                   .Replace('\r', '\n')
                   .Split('\n')
                   .ToList();

        /// <summary>La línea de cuantificación que va bajo la conclusión: solo los datos
        /// marcados, en el orden de la pantalla. Null si no se marcó ninguno.</summary>
        private static string? BuildQuantificationLine(SampleReport report)
        {
            var partes = new List<string>();
            if (report.HasAtypicalCells && !string.IsNullOrWhiteSpace(report.AtypicalCellsPercent))
                partes.Add($"Células atípicas: {report.AtypicalCellsPercent!.Trim()} %");
            if (report.HasLod && !string.IsNullOrWhiteSpace(report.LodValue))
                partes.Add($"LOD: {report.LodValue!.Trim()}");
            if (report.HasLloq && !string.IsNullOrWhiteSpace(report.LloqValue))
                partes.Add($"LLOQ: {report.LloqValue!.Trim()}");
            if (report.HasAcquiredEvents && !string.IsNullOrWhiteSpace(report.AcquiredEventsValue))
                partes.Add($"Eventos adquiridos: {report.AcquiredEventsValue!.Trim()}");

            return partes.Count == 0 ? null : string.Join("    ", partes);
        }

        /// <summary>Las frases de calidad de la muestra marcadas, una por línea. Salen del
        /// texto ya resuelto (ResolveAnalyticalLimitationsAsync), nunca del catálogo en vivo:
        /// reescribir una frase no debe cambiar un informe ya emitido.</summary>
        private static List<string> AnalyticalLimitationsFor(SampleReport report)
            => string.IsNullOrWhiteSpace(report.AnalyticalLimitationsText)
               ? new List<string>()
               : SplitLines(report.AnalyticalLimitationsText!).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();

        /// <summary>Rellena en memoria el texto de las limitaciones si el informe todavía no lo
        /// tiene congelado (o sea, antes de validarlo), para que la vista previa enseñe lo
        /// mismo que se imprimirá. Al validar se congela de verdad en la base de datos.</summary>
        private async Task ResolveAnalyticalLimitationsAsync(SampleReport report)
        {
            if (!string.IsNullOrWhiteSpace(report.AnalyticalLimitationsText)) return;
            report.AnalyticalLimitationsText = await ComputeAnalyticalLimitationsTextAsync(_db, report);
        }

        /// <summary>Resuelve los ids marcados a sus frases, en el orden del catálogo. Estático y
        /// con el contexto por parámetro para poder congelarlo también al validar
        /// (DownloadsController), igual que se hace con las versiones de panel.</summary>
        public static async Task<string?> ComputeAnalyticalLimitationsTextAsync(ApplicationDbContext db, SampleReport report)
        {
            if (string.IsNullOrWhiteSpace(report.SelectedAnalyticalLimitationIds)) return null;

            var ids = report.SelectedAnalyticalLimitationIds!
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => int.TryParse(x.Trim(), out var id) ? id : 0)
                .Where(id => id > 0)
                .ToList();
            if (ids.Count == 0) return null;

            var textos = await db.AnalyticalLimitations.AsNoTracking()
                .Where(l => ids.Contains(l.Id))
                .OrderBy(l => l.DisplayOrder).ThenBy(l => l.Text)
                .Select(l => l.Text)
                .ToListAsync();

            return textos.Count == 0 ? null : string.Join("\n", textos);
        }

        /// <summary>Estudios previos seleccionados para incrustar en el informe (F-9), con
        /// datos frescos del servidor -- nunca se confía en nada que venga del cliente más
        /// allá del propio SampleReport ya cargado. Compartido por GeneratePdfAsync y
        /// GenerateOdtAsync para no duplicar el filtrado/orden.</summary>
        private async Task<List<PatientStudyHistoryItem>> GetSelectedPreviousStudiesAsync(SampleReport report)
        {
            if (!report.ShowPreviousStudies || string.IsNullOrWhiteSpace(report.PreviousStudiesSelectedSampleIds))
                return new List<PatientStudyHistoryItem>();

            var selectedIds = report.PreviousStudiesSelectedSampleIds
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => int.TryParse(x.Trim(), out var id) ? id : (int?)null)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .ToHashSet();
            if (selectedIds.Count == 0) return new List<PatientStudyHistoryItem>();

            var patientId = report.Sample?.ClinicalRequest?.Patient?.Id;
            if (patientId is null) return new List<PatientStudyHistoryItem>();

            var history = await _patientService.GetPatientHistoryAsync(patientId.Value);
            return history.Where(h => selectedIds.Contains(h.SampleId)).OrderBy(h => h.ReceivedAtUtc).ToList();
        }

        public async Task<byte[]> GeneratePdfAsync(SampleReport report)
        {
            // Ensure full loading
            var fullReport = await _db.SampleReports
                .Include(r => r.Sample).ThenInclude(s => s.ClinicalRequest).ThenInclude(cr => cr.Patient)
                .Include(r => r.Sample).ThenInclude(s => s.Panels).ThenInclude(sp => sp.PanelVersion).ThenInclude(pv => pv!.Panel)
                // Los tubos hacen falta para saber qué paneles se leyeron de verdad (la línea
                // "Versión de panel" solo declara los empleados). Sin este Include la colección
                // llega vacía y la línea desaparecería en silencio.
                .Include(r => r.Sample).ThenInclude(s => s.Panels).ThenInclude(sp => sp.Tubes)
                // Los tubos de la VERSIÓN de panel: ahí viven las notas de alcance de
                // acreditación. SampleTube congela MarkerList pero no Notes, y no hace falta
                // congelarlas: una versión publicada es inmutable (M-4), así que la nota de
                // CD34-v02/T1 no puede cambiar nunca. Una sola fuente de verdad.
                .Include(r => r.Sample).ThenInclude(s => s.Panels).ThenInclude(sp => sp.PanelVersion).ThenInclude(pv => pv!.Tubes)
                // sp.Panel da el NOMBRE del panel. Sin este Include el listado salia con un
                // guion en su lugar: el texto lo generaba antes el editor, donde si estaba.
                .Include(r => r.Sample).ThenInclude(s => s.Panels).ThenInclude(sp => sp.Panel)
                .Include(r => r.MarkerValues).ThenInclude(mv => mv.Marker)
                .Include(r => r.Signatories).ThenInclude(rs => rs.User)
                // Los motivos de rechazo/salvedad elegidos: son el dato autoritativo del
                // apartado de rechazo, por encima del texto libre que se propuso a partir
                // de ellos y que pudo quedarse vacío.
                .Include(r => r.Sample).ThenInclude(s => s.ReceptionIssues).ThenInclude(i => i.RejectionReason)
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == report.Id) ?? report;

            // Solo los paneles con algún tubo leído: la línea documenta la versión de lo que
            // se EMPLEÓ, y debe ser coherente con PanelsUsedText. Incluyendo todos los paneles
            // de la muestra, el informe declaraba la versión de paneles solicitados pero nunca
            // leídos (M-4).
            var panelVersionsText = PanelVersionsTextFor(fullReport);
            await ResolveAnalyticalLimitationsAsync(fullReport);
            var notaPanelManual = await CustomPanelScopeNoteAsync();

            var logoBase64 = await _masterService.GetSettingAsync("Header:LogoBase64");

            var logoAlignment = await _masterService.GetSettingAsync("Header:LogoAlignment") ?? "Left";
            var logoWidthStr = await _masterService.GetSettingAsync("Header:LogoWidth");
            int.TryParse(logoWidthStr, out int logoWidth);
            if (logoWidth <= 0) logoWidth = 140;

            var headerLine1 = await _masterService.GetSettingAsync("Header:Line1") ?? "LABORATORIO DE HEMATOLOGÍA";
            var headerLine2 = await _masterService.GetSettingAsync("Header:Line2") ?? "CITOMETRÍA DE FLUJO";

            // F-9: se calcula fuera de Document.Create porque el constructor de QuestPDF es
            // síncrono -- no se puede await dentro del lambda de page.Content().
            var previousStudies = await GetSelectedPreviousStudiesAsync(fullReport);

            // Igual que lo anterior: la declaracion de acreditacion lee ajustes, asi que se
            // resuelve aqui. Se calcula sobre los MISMOS tubos que se van a imprimir.
            var declaracion = await DeclaracionAsync(
                BuildTubosEmpleados(fullReport.Sample, notaPanelManual).Select(t => t.Acreditado));

            var doc = Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(1.5f, Unit.Centimetre);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(x => x.FontSize(10).FontFamily(Fonts.Arial));

                    // --- CABECERA (Repetida en cada página) ---
                    page.Header().Column(headerCol =>
                    {
                        var patient = fullReport.Sample?.ClinicalRequest?.Patient;
                        var request = fullReport.Sample?.ClinicalRequest;
                        var sample = fullReport.Sample;

                        // Logo and Configured Texts
                        headerCol.Item().PaddingBottom(10).Column(topCol =>
                        {
                            if (!string.IsNullOrEmpty(logoBase64))
                            {
                                try {
                                    var bytes = Convert.FromBase64String(logoBase64);
                                    var img = topCol.Item();
                                    if (logoAlignment == "Center") img = img.AlignCenter();
                                    else if (logoAlignment == "Right") img = img.AlignRight();
                                    img.Width(logoWidth).Image(bytes);
                                } catch { }
                            }

                            var txtCol = topCol.Item().PaddingTop(5);
                            if (logoAlignment == "Center") txtCol = txtCol.AlignCenter();
                            else if (logoAlignment == "Right") txtCol = txtCol.AlignRight();
                            
                            txtCol.Column(c => {
                                c.Item().Text(headerLine1).FontSize(11).FontColor(Colors.Grey.Medium);
                                c.Item().Text(headerLine2).FontSize(11).FontColor(Colors.Grey.Medium);
                            });
                        });

                        // Tipo de muestra (A-3): campo propio de la entidad, ya no se extrae por
                        // regex del texto de Diagnosis.
                        var finalMotivo = sample?.Diagnosis ?? "";
                        var finalTipoMuestra = sample == null
                            ? ""
                            : sample.SampleType == SampleType.Otros
                                ? (sample.SampleTypeOther ?? "Otros")
                                : sample.SampleType.ToDisplayName();

                        // REGISTRO DIFERIDO (F-8): distintivo visual obligatorio — un informe con
                        // fecha de recepción anterior a su creación levanta sospecha en auditoría
                        // sin esta marca visible.
                        if (sample?.IsDeferredEntry == true)
                        {
                            headerCol.Item().Background(Colors.Amber.Lighten3).Padding(4)
                                .Text($"⚠ REGISTRO DIFERIDO (modo contingencia) — {sample.DeferredEntryReason}").FontSize(9).Bold();
                        }

                        // Black divider
                        headerCol.Item().BorderTop(1.5f).BorderBottom(1.5f).BorderColor(Colors.Black).PaddingVertical(8).Column(dataCol =>
                        {
                            dataCol.Item().PaddingBottom(4).Row(r =>
                            {
                                r.RelativeItem(5).Text(t => { t.Span("NOMBRE: ").Bold(); t.Span(patient?.FullName ?? "").FontSize(10); });
                                r.RelativeItem(3).Text(t => { t.Span("NHC: ").Bold(); t.Span(patient?.NHC ?? "").FontSize(10); });
                                r.RelativeItem(2).Text(t => { t.Span("NASI: ").Bold(); t.Span(patient?.NASI ?? "").FontSize(10); });
                            });

                            dataCol.Item().PaddingBottom(4).Row(r =>
                            {
                                r.RelativeItem(5).Text(t => { t.Span("FECHA DE MUESTRA: ").Bold(); t.Span(sample != null ? _localTimeService.ToLocal(sample.ReceptionDate).ToString("dd/MM/yyyy HH:mm") : "").FontSize(10); });
                                r.RelativeItem(5).Text(t => { t.Span("FECHA INFORME: ").Bold(); t.Span((_localTimeService.ToLocal(fullReport.ReportDate) ?? _localTimeService.NowLocal()).ToString("dd/MM/yyyy")).FontSize(10); });
                            });

                            dataCol.Item().PaddingBottom(4).Row(r =>
                            {
                                // Reparto 3/5/2,5 y no 4/3/3: el nº de muestra tiene ancho fijo
                                // (AA-NNNNN) y le sobraba sitio, mientras que "TIPO DE MUESTRA:
                                // Sangre periférica" no cabía y partía en dos líneas. El espacio
                                // sobrante del primero pasa al segundo, que es el que varía.
                                r.RelativeItem(3).Text(t => { t.Span("Nº MUESTRA: ").Bold(); t.Span(sample?.SampleNumber ?? "").FontSize(10); });
                                r.RelativeItem(5).Text(t => { t.Span("TIPO DE MUESTRA: ").Bold(); t.Span(finalTipoMuestra).FontSize(10); });
                                r.RelativeItem(2.5f).Text(t => { t.Span("Nº PETICIÓN: ").Bold(); t.Span(request?.RequestNumber ?? "").FontSize(10); });
                            });

                            dataCol.Item().PaddingBottom(4).Row(r =>
                            {
                                r.RelativeItem(5).Text(t => { t.Span("SERVICIO: ").Bold(); t.Span(request?.OriginService ?? "").FontSize(10); });
                                r.RelativeItem(5).Text(t => { t.Span("SOLICITANTE: ").Bold(); t.Span(request?.DoctorName ?? "").FontSize(10); });
                            });

                            dataCol.Item().Row(r =>
                            {
                                r.RelativeItem().Text(t => { t.Span("MOTIVO: ").Bold(); t.Span(finalMotivo).FontSize(10); });
                            });
                        });
                    });

                    // --- CONTENIDO PRINCIPAL ---
                    page.Content().PaddingVertical(15).Column(col =>
                    {
                        var titleColor = "#6D9EEB";
                        var monoFont = Fonts.CourierNew;

                        col.Item().PaddingBottom(10).Text("INFORME").FontSize(14).Bold().FontColor(titleColor);

                        if (!string.IsNullOrWhiteSpace(fullReport.ReportBody))
                        {
                            // Using Monospaced font for the body to preserve tabular alignment from web editor
                            col.Item().PaddingBottom(15).Text(fullReport.ReportBody).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                        }

                        // Marcadores. Con varias poblaciones el texto guardado trae las líneas
                        // "Población N:" intercaladas; se imprimen en negrita para separar los
                        // clones de un vistazo (ver MarkerPopulations).
                        if (!string.IsNullOrWhiteSpace(fullReport.MarkersSummary))
                        {
                            col.Item().PaddingBottom(5).Text("MARCADORES").FontSize(11).FontColor(titleColor);
                            foreach (var linea in SplitLines(fullReport.MarkersSummary))
                            {
                                var esEncabezado = MarkerPopulations.IsLabel(linea);
                                col.Item().PaddingBottom(esEncabezado ? 1 : 4)
                                   .Text(t =>
                                   {
                                       var span = t.Span(linea).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                                       if (esEncabezado) span.Bold();
                                   });
                            }
                        }

                        // Texto Adicional (sin título explícito, debajo de marcadores según solicitud)
                        if (!string.IsNullOrWhiteSpace(fullReport.AdditionalText))
                        {
                            col.Item().PaddingBottom(15).Text(fullReport.AdditionalText).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                        }
                        else
                        {
                            // Expand the padding if there is no AdditionalText, so Panels Used isn't cramped
                            if (!string.IsNullOrWhiteSpace(fullReport.MarkersSummary))
                                col.Item().PaddingBottom(11); 
                        }

                        var tubosEmpleados = BuildTubosEmpleados(fullReport.Sample, notaPanelManual);

                        if (tubosEmpleados.Any() || !string.IsNullOrWhiteSpace(fullReport.PanelsUsedText))
                        {
                            col.Item().PaddingBottom(5).Text("PANELES EMPLEADOS").FontSize(11).FontColor(titleColor);

                            if (tubosEmpleados.Any())
                            {
                                // Cada tubo en su fila, con la nota de alcance de acreditación a la
                                // derecha. Se pinta desde los datos y no desde PanelsUsedText para que
                                // la declaración de alcance no dependa de un campo de texto editable.
                                foreach (var (descripcion, nota, acreditado) in tubosEmpleados)
                                {
                                    // El simbolo va con el MISMO formato que el texto al que
                                    // acompaña, como exige el §9.1.a: misma fuente y cuerpo que
                                    // la linea del tubo, no en pequeño ni en gris.
                                    var marcado = declaracion.MarcarTubosNoAcreditados && !acreditado
                                        ? descripcion + " " + Acreditacion.Simbolo
                                        : descripcion;
                                    col.Item().PaddingBottom(1).Row(fila =>
                                    {
                                        fila.RelativeItem(3).Text(marcado).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                                        fila.RelativeItem(2).AlignRight().Text(nota).FontSize(8).FontColor(Colors.Grey.Darken1).LineHeight(1.1f);
                                    });
                                }
                                col.Item().PaddingBottom(!string.IsNullOrWhiteSpace(panelVersionsText) ? 2 : 15);
                            }
                            else
                            {
                                // Sin tubos resolubles (estudios antiguos o informes redactados a
                                // mano) se conserva el texto libre, para no vaciar el apartado.
                                col.Item().PaddingBottom(!string.IsNullOrWhiteSpace(panelVersionsText) ? 2 : 15).Text(fullReport.PanelsUsedText).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                            }

                            if (!string.IsNullOrWhiteSpace(panelVersionsText))
                            {
                                // Trazabilidad de versión exacta (M-4), independiente del texto libre de arriba.
                                col.Item().PaddingBottom(4).Text($"Versión de panel: {panelVersionsText}").FontSize(8).FontColor(Colors.Grey.Medium);
                            }
                        }

                        // Equipo y software empleados: va junto a los paneles porque documenta
                        // lo mismo, cómo se obtuvo el resultado, y no el resultado en sí.
                        var equipo = BuildEquipoEmpleado(fullReport);
                        if (equipo.Any())
                        {
                            foreach (var (etiqueta, valor) in equipo)
                            {
                                col.Item().PaddingBottom(1).Text($"{etiqueta}: {valor}").FontSize(8).FontColor(Colors.Grey.Medium);
                            }
                            col.Item().PaddingBottom(15);
                        }

                        // LIMITACIONES (F-4): la salvedad de recepción debe constar en el informe (cl. 7.4).
                        // Solo para "con salvedad" -- el rechazo tiene su propio apartado más abajo.
                        if (fullReport.Sample?.ReceptionStatus == ReceptionStatus.ConSalvedad && !string.IsNullOrWhiteSpace(fullReport.Sample.ReceptionCaveatForReport))
                        {
                            col.Item().PaddingBottom(5).Text("LIMITACIONES").FontSize(11).FontColor(titleColor);
                            col.Item().PaddingBottom(15).Text(fullReport.Sample!.ReceptionCaveatForReport!).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                        }

                        // MUESTRA RECHAZADA PREANALÍTICAMENTE (cl. 7.4): documenta el rechazo, su
                        // motivo y, si consta, que se notificó al peticionario -- trazabilidad de
                        // la no conformidad preanalítica, no solo del resultado.
                        if (fullReport.Sample?.ReceptionStatus == ReceptionStatus.Rechazada)
                        {
                            col.Item().PaddingBottom(5).Text("MUESTRA RECHAZADA PREANALÍTICAMENTE").FontSize(11).FontColor(titleColor);
                            var motivosRechazo = ReceptionIssueLines(fullReport.Sample);
                            foreach (var motivo in motivosRechazo)
                                col.Item().Text(motivo).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                            if (motivosRechazo.Any()) col.Item().PaddingBottom(5);
                            if (fullReport.Sample.RequesterNotified)
                            {
                                col.Item().PaddingBottom(15).Text(t =>
                                {
                                    t.Span("Peticionario notificado. ").FontSize(9).FontFamily(monoFont);
                                    if (!string.IsNullOrWhiteSpace(fullReport.Sample.NotificationNotes))
                                        t.Span(fullReport.Sample.NotificationNotes!).FontSize(9).FontFamily(monoFont);
                                });
                            }
                            else
                            {
                                col.Item().PaddingBottom(15);
                            }
                        }

                        var cuantificacion = BuildQuantificationLine(fullReport);
                        var limitaciones = AnalyticalLimitationsFor(fullReport);

                        if (!string.IsNullOrWhiteSpace(fullReport.Conclusions) || cuantificacion != null || limitaciones.Any())
                        {
                            col.Item().PaddingBottom(5).Text("CONCLUSIÓN").FontSize(11).FontColor(titleColor);

                            if (!string.IsNullOrWhiteSpace(fullReport.Conclusions))
                            {
                                // La interpretacion solo esta amparada si lo esta todo lo
                                // empleado; si no, se marca como el resto (§9.1.d). Se marca el
                                // texto y no el titulo del apartado porque bajo ese mismo
                                // titulo va la cuantificacion, que es un resultado analitico.
                                var conclusion = declaracion.MarcarConclusion
                                    ? fullReport.Conclusions!.TrimEnd() + " " + Acreditacion.Simbolo
                                    : fullReport.Conclusions;
                                col.Item().Text(conclusion).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                            }

                            // Calidad de la muestra: una frase por línea, tal y como se marcaron.
                            foreach (var limitacion in limitaciones)
                                col.Item().Text(limitacion).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);

                            // La cuantificación cierra el apartado, separada por una línea en blanco
                            // de lo que tenga encima —la conclusión, las frases de calidad o las dos—. Sin esa
                            // separación quedaba pegada al texto de la conclusión y costaba distinguirlas.
                            if (cuantificacion != null)
                            {
                                var hayTextoEncima = !string.IsNullOrWhiteSpace(fullReport.Conclusions) || limitaciones.Any();
                                col.Item().PaddingTop(hayTextoEncima ? 11 : 0)
                                   .Text(cuantificacion).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                            }

                            col.Item().PaddingBottom(15);
                        }

                        bool isFirstAlert = true;

                        if (fullReport.HasCriticalValueAlert)
                        {
                            var item = col.Item();
                            if (isFirstAlert)
                            {
                                item = item.PaddingTop(50);
                                isFirstAlert = false;
                            }
                            item.PaddingBottom(5).Text(t => 
                            {
                                t.Span("Aviso de valor crítico a/fecha: ").Bold().FontSize(9).FontFamily(monoFont);
                                t.Span(fullReport.CriticalValueText ?? "").FontSize(9).FontFamily(monoFont);
                            });
                        }

                        if (fullReport.HasBiobank)
                        {
                            var item = col.Item();
                            if (isFirstAlert)
                            {
                                item = item.PaddingTop(50);
                                isFirstAlert = false;
                            }
                            item.PaddingBottom(5).Text(t => 
                            {
                                t.Span("Muestra enviada a Biobanco").Bold().FontSize(9).FontFamily(monoFont);
                                if (!string.IsNullOrWhiteSpace(fullReport.BiobankText))
                                {
                                    t.Span(" " + fullReport.BiobankText).FontSize(9).FontFamily(monoFont);
                                }
                            });
                        }

                        if (fullReport.HasGenomics)
                        {
                            var item = col.Item();
                            if (isFirstAlert)
                            {
                                item = item.PaddingTop(50);
                                isFirstAlert = false;
                            }
                            item.PaddingBottom(5).Text(t => 
                            {
                                t.Span("Muestra enviada a Medicina Xenómica").Bold().FontSize(9).FontFamily(monoFont);
                                if (!string.IsNullOrWhiteSpace(fullReport.GenomicsText))
                                {
                                    t.Span(" " + fullReport.GenomicsText).FontSize(9).FontFamily(monoFont);
                                }
                            });
                        }

                        if (fullReport.HasNgs)
                        {
                            var item = col.Item();
                            if (isFirstAlert)
                            {
                                item = item.PaddingTop(50);
                                isFirstAlert = false;
                            }
                            item.PaddingBottom(5).Text(t => 
                            {
                                t.Span("Muestra remitida para estudio NGS").Bold().FontSize(9).FontFamily(monoFont);
                                if (!string.IsNullOrWhiteSpace(fullReport.NgsText))
                                {
                                    t.Span(" " + fullReport.NgsText).FontSize(9).FontFamily(monoFont);
                                }
                            });
                        }

                        // ESTUDIOS PREVIOS (F-9): página nueva tras conclusión y firmas. El
                        // pie de página ("Validado por:") se repite también aquí porque
                        // page.Footer() se repite en toda página de este page.Content() --
                        // efecto colateral aceptado (cada página queda autovalidada).
                        if (previousStudies.Any())
                        {
                            col.Item().PageBreak();
                            col.Item().PaddingBottom(10).Text("ESTUDIOS PREVIOS").FontSize(14).Bold().FontColor(titleColor);

                            foreach (var h in previousStudies)
                            {
                                var dateStr = h.ReceivedAtUtc.HasValue ? _localTimeService.ToLocal(h.ReceivedAtUtc.Value).ToString("dd/MM/yyyy") : "—";
                                col.Item().PaddingBottom(2).Text($"{dateStr}   {h.SampleNumber} {h.SampleType.ToCode()}").FontSize(10).Bold();

                                if (fullReport.ShowPreviousMotivo && !string.IsNullOrWhiteSpace(h.Diagnosis))
                                {
                                    col.Item().Text(t =>
                                    {
                                        t.Span("Motivo de solicitud: ").Bold().FontSize(9);
                                        t.Span(h.Diagnosis).FontSize(9);
                                    });
                                }
                                if (fullReport.ShowPreviousReportBody && !string.IsNullOrWhiteSpace(h.ReportBody))
                                {
                                    col.Item().Text(h.ReportBody).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                                }
                                if (fullReport.ShowPreviousMarkers && !string.IsNullOrWhiteSpace(h.MarkersSummary))
                                {
                                    col.Item().Text(h.MarkersSummary).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                                }
                                // Mismo orden que en el informe: el texto adicional va tras los marcadores.
                                if (fullReport.ShowPreviousAdditionalText && !string.IsNullOrWhiteSpace(h.AdditionalText))
                                {
                                    col.Item().Text(h.AdditionalText).FontSize(9).FontFamily(monoFont).LineHeight(1.1f);
                                }
                                if (fullReport.ShowPreviousConclusions && !string.IsNullOrWhiteSpace(h.Conclusions))
                                {
                                    col.Item().Text(t =>
                                    {
                                        t.Span("Conclusión: ").Bold().FontSize(9);
                                        t.Span(h.Conclusions).FontSize(9);
                                    });
                                }

                                col.Item().PaddingBottom(12);
                            }
                        }
                    });

                    // --- PIE DE PÁGINA ---
                    page.Footer().PaddingTop(10).Row(r =>
                    {
                        r.RelativeItem().Column(c =>
                        {
                            if (!string.IsNullOrWhiteSpace(fullReport.SelectedSignatures))
                            {
                                var facs = fullReport.SelectedSignatures.Contains("|") 
                                    ? fullReport.SelectedSignatures.Split('|', StringSplitOptions.RemoveEmptyEntries)
                                    : fullReport.SelectedSignatures.Split(',', StringSplitOptions.RemoveEmptyEntries);
                                
                                c.Item().PaddingBottom(4).Text("Validado por:").FontSize(9).Bold();

                                c.Item().Row(sigRow => {
                                    foreach (var fac in facs) {
                                        sigRow.RelativeItem().Column(facCol => {
                                            facCol.Item().Text(fac.Trim()).FontSize(8).Bold();
                                            facCol.Item().Text("F.E.A. Hematología").FontSize(8);
                                        });
                                    }
                                });

                                var saveDate = _localTimeService.ToLocal(fullReport.UpdatedAtUtc ?? fullReport.CreatedAtUtc);
                                c.Item().PaddingTop(8).Text($"Fecha de informe: {saveDate:dd-MM-yyyy, HH:mm}").FontSize(8);
                            }
                        });
                        
                        // Sin AlignRight en la columna: encogeria al ancho del texto y dejaria
                        // el numero de pagina descolocado. La alineacion se pone por elemento.
                        r.RelativeItem().Column(der =>
                        {
                            // --- ACREDITACION ENAC (CEA-ENAC-01 Rev. 32) ---
                            // §6.2.c: al menos en la primera pagina -> ShowOnce. Abajo y en la
                            // posicion mas alejada posible de la firma, que ocupa la columna
                            // izquierda de este mismo pie (§6.2.c.ii).
                            //
                            // Cuerpo 10, el del documento, NO el 8 del resto del pie: el §10.2
                            // exige la frase "en el mismo tamaño de letra que el usado en el
                            // cuerpo del documento" y el §9.1.a lo mismo para la leyenda.
                            //
                            // Referencia y leyenda van juntas a proposito: la NOTA IMPORTANTE
                            // del §9.1.d pide que se perciban "de un unico golpe de vista".
                            if (!declaracion.EstaVacia)
                            {
                                der.Item().ShowOnce().PaddingBottom(6).Column(enac =>
                                {
                                    if (declaracion.HayReferencia)
                                    {
                                        // §6.2.a: el titular, tal cual figura en el certificado.
                                        enac.Item().Text($"Informe emitido por: {declaracion.Titular}").FontSize(10);
                                        enac.Item().Text(declaracion.Referencia).FontSize(10);
                                    }
                                    if (declaracion.Leyenda.Length > 0)
                                        enac.Item().PaddingTop(declaracion.HayReferencia ? 3 : 0)
                                            .Text(declaracion.Leyenda).FontSize(10);
                                });
                            }

                            der.Item().AlignRight().Text(x =>
                            {
                                x.Span("Página ").FontSize(8).FontColor(Colors.Grey.Medium);
                                x.CurrentPageNumber().FontSize(8).FontColor(Colors.Grey.Medium);
                                x.Span(" / ").FontSize(8).FontColor(Colors.Grey.Medium);
                                x.TotalPages().FontSize(8).FontColor(Colors.Grey.Medium);
                            });
                        });
                    });
                });
            });

            return doc.GeneratePdf();
        }

        public async Task<byte[]> GenerateOdtAsync(SampleReport report)
        {
            // Ensure full loading
            var fullReport = await _db.SampleReports
                .Include(r => r.Sample).ThenInclude(s => s.ClinicalRequest).ThenInclude(cr => cr.Patient)
                .Include(r => r.Sample).ThenInclude(s => s.Panels).ThenInclude(sp => sp.PanelVersion).ThenInclude(pv => pv!.Panel)
                // Los tubos hacen falta para saber qué paneles se leyeron de verdad (la línea
                // "Versión de panel" solo declara los empleados). Sin este Include la colección
                // llega vacía y la línea desaparecería en silencio.
                .Include(r => r.Sample).ThenInclude(s => s.Panels).ThenInclude(sp => sp.Tubes)
                // Los tubos de la VERSIÓN de panel: ahí viven las notas de alcance de
                // acreditación. SampleTube congela MarkerList pero no Notes, y no hace falta
                // congelarlas: una versión publicada es inmutable (M-4), así que la nota de
                // CD34-v02/T1 no puede cambiar nunca. Una sola fuente de verdad.
                .Include(r => r.Sample).ThenInclude(s => s.Panels).ThenInclude(sp => sp.PanelVersion).ThenInclude(pv => pv!.Tubes)
                // sp.Panel da el NOMBRE del panel. Sin este Include el listado salia con un
                // guion en su lugar: el texto lo generaba antes el editor, donde si estaba.
                .Include(r => r.Sample).ThenInclude(s => s.Panels).ThenInclude(sp => sp.Panel)
                .Include(r => r.MarkerValues).ThenInclude(mv => mv.Marker)
                .Include(r => r.Signatories).ThenInclude(rs => rs.User)
                .Include(r => r.Sample).ThenInclude(s => s.ReceptionIssues).ThenInclude(i => i.RejectionReason)
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == report.Id) ?? report;

            await ResolveAnalyticalLimitationsAsync(fullReport);
            var notaPanelManualOdt = await CustomPanelScopeNoteAsync();
            // Misma declaracion que el PDF y calculada igual: el ODT acaba impreso y entregado,
            // asi que esta sujeto a las mismas reglas.
            var declaracionOdt = await DeclaracionAsync(
                BuildTubosEmpleados(fullReport.Sample, notaPanelManualOdt).Select(t => t.Acreditado));

            var logoBase64 = await _masterService.GetSettingAsync("Header:LogoBase64");
            var logoAlignment = await _masterService.GetSettingAsync("Header:LogoAlignment") ?? "Left";
            var headerLine1 = await _masterService.GetSettingAsync("Header:Line1") ?? "LABORATORIO DE HEMATOLOGÍA";
            var headerLine2 = await _masterService.GetSettingAsync("Header:Line2") ?? "CITOMETRÍA DE FLUJO";
            var previousStudies = await GetSelectedPreviousStudiesAsync(fullReport);

            using var ms = new MemoryStream();
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
            {
                // 1. mimetype (MUST be first and UNCOMPRESSED)
                var mimetypeEntry = archive.CreateEntry("mimetype", CompressionLevel.NoCompression);
                using (var stream = mimetypeEntry.Open())
                {
                    byte[] mimetypeBytes = Encoding.ASCII.GetBytes("application/vnd.oasis.opendocument.text");
                    stream.Write(mimetypeBytes, 0, mimetypeBytes.Length);
                }

                bool hasLogo = !string.IsNullOrEmpty(logoBase64);
                byte[]? logoBytes = null;
                if (hasLogo)
                {
                    try {
                        logoBytes = Convert.FromBase64String(logoBase64!);
                        var logoEntry = archive.CreateEntry("Pictures/logo.png");
                        using (var stream = logoEntry.Open())
                        {
                            stream.Write(logoBytes, 0, logoBytes.Length);
                        }
                    } catch { hasLogo = false; }
                }

                // 2. META-INF/manifest.xml
                var manifestEntry = archive.CreateEntry("META-INF/manifest.xml");
                using (var writer = new StreamWriter(manifestEntry.Open()))
                {
                    var manifest = new StringBuilder();
                    manifest.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
                    manifest.Append("<manifest:manifest xmlns:manifest=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\" manifest:version=\"1.2\">");
                    manifest.Append("<manifest:file-entry manifest:full-path=\"/\" manifest:version=\"1.2\" manifest:media-type=\"application/vnd.oasis.opendocument.text\"/>");
                    manifest.Append("<manifest:file-entry manifest:full-path=\"content.xml\" manifest:media-type=\"text/xml\"/>");
                    manifest.Append("<manifest:file-entry manifest:full-path=\"styles.xml\" manifest:media-type=\"text/xml\"/>");
                    manifest.Append("<manifest:file-entry manifest:full-path=\"meta.xml\" manifest:media-type=\"text/xml\"/>");
                    if (hasLogo)
                    {
                        manifest.Append("<manifest:file-entry manifest:full-path=\"Pictures/logo.png\" manifest:media-type=\"image/png\"/>");
                    }
                    manifest.Append("</manifest:manifest>");
                    writer.Write(manifest.ToString());
                }

                // 3. meta.xml
                var metaEntry = archive.CreateEntry("meta.xml");
                using (var writer = new StreamWriter(metaEntry.Open()))
                {
                    writer.Write(GenerateOdtMetaXml());
                }

                // 4. styles.xml
                var stylesEntry = archive.CreateEntry("styles.xml");
                using (var writer = new StreamWriter(stylesEntry.Open()))
                {
                    writer.Write(GenerateOdtStylesXml());
                }

                // 5. content.xml
                var contentEntry = archive.CreateEntry("content.xml");
                using (var writer = new StreamWriter(contentEntry.Open()))
                {
                    writer.Write(GenerateOdtContentXml(fullReport, hasLogo, headerLine1, headerLine2, logoAlignment, previousStudies, notaPanelManualOdt, declaracionOdt));
                }
            }

            return ms.ToArray();
        }

        private string GenerateOdtContentXml(SampleReport report, bool hasLogo, string header1, string header2, string logoAlignment, List<PatientStudyHistoryItem> previousStudies, string notaPanelManual, DeclaracionAcreditacion declaracion)
        {
            var sb = new StringBuilder();
            sb.Append(@"<?xml version=""1.0"" encoding=""UTF-8""?>");
            sb.Append(@"<office:document-content xmlns:office=""urn:oasis:names:tc:opendocument:xmlns:office:1.0"" xmlns:style=""urn:oasis:names:tc:opendocument:xmlns:style:1.0"" xmlns:text=""urn:oasis:names:tc:opendocument:xmlns:text:1.0"" xmlns:table=""urn:oasis:names:tc:opendocument:xmlns:table:1.0"" xmlns:draw=""urn:oasis:names:tc:opendocument:xmlns:drawing:1.0"" xmlns:fo=""urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0"" xmlns:xlink=""http://www.w3.org/1999/xlink"" xmlns:dc=""http://purl.org/dc/elements/1.1/"" xmlns:meta=""urn:oasis:names:tc:opendocument:xmlns:meta:1.0"" xmlns:number=""urn:oasis:names:tc:opendocument:xmlns:datastyle:1.0"" xmlns:svg=""http://www.w3.org/2000/svg"" xmlns:chart=""urn:oasis:names:tc:opendocument:xmlns:chart:1.0"" xmlns:dr3d=""urn:oasis:names:tc:opendocument:xmlns:dr3d:1.0"" xmlns:math=""http://www.w3.org/1998/Math/MathML"" xmlns:form=""urn:oasis:names:tc:opendocument:xmlns:form:1.0"" xmlns:script=""urn:oasis:names:tc:opendocument:xmlns:script:1.0"" xmlns:ooo=""http://openoffice.org/2004/office"" xmlns:ooow=""http://openoffice.org/2004/writer"" xmlns:oooc=""http://openoffice.org/2004/calc"" xmlns:dom=""http://www.w3.org/2001/xml-events"" xmlns:xforms=""http://www.w3.org/2002/xforms"" xmlns:xsd=""http://www.w3.org/2001/XMLSchema"" xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"" xmlns:rpt=""http://openoffice.org/2005/report"" xmlns:of=""urn:oasis:names:tc:opendocument:xmlns:of:1.2"" xmlns:xhtml=""http://www.w3.org/1999/xhtml"" xmlns:grddl=""http://www.w3.org/2003/g/data-view#"" xmlns:officeooo=""http://openoffice.org/2009/office"" xmlns:tableooo=""http://openoffice.org/2009/table"" xmlns:drawooo=""http://openoffice.org/2010/draw"" xmlns:calcext=""urn:oasis:names:tc:opendocument:xmlns:calculation-ext:1.0"" xmlns:loext=""urn:oasis:names:tc:opendocument:xmlns:ext:1.0"" xmlns:field=""urn:openoffice:names:experimental:ooo-ms-interop:xmlns:field:1.0"" office:version=""1.2"">");
            
            sb.Append("<office:body><office:text>");
            
            var alignStyle = logoAlignment == "Center" ? "AlignCenter" : (logoAlignment == "Right" ? "AlignRight" : "AlignLeft");

            // Header Logo
            if (hasLogo)
            {
                sb.Append($@"<text:p text:style-name=""{alignStyle}""><draw:frame draw:name=""logo"" text:anchor-type=""as-char"" svg:width=""3.5cm"" svg:height=""1.4cm"" draw:z-index=""0""><draw:image xlink:href=""Pictures/logo.png"" xlink:type=""simple"" xlink:show=""embed"" xlink:actuate=""onLoad""/></draw:frame></text:p>");
            }

            // Header Texts
            sb.Append($@"<text:p text:style-name=""{alignStyle}""><text:span text:style-name=""GreyText"">{EncodeForOdt(header1)}</text:span></text:p>");
            sb.Append($@"<text:p text:style-name=""{alignStyle}""><text:span text:style-name=""GreyText"">{EncodeForOdt(header2)}</text:span></text:p>");

            // Demographics Table
            var p = report.Sample?.ClinicalRequest?.Patient;
            var r = report.Sample?.ClinicalRequest;
            var s = report.Sample;

            // REGISTRO DIFERIDO (F-8): distintivo visual obligatorio, ver GeneratePdfAsync.
            if (s?.IsDeferredEntry == true)
            {
                sb.Append($@"<text:p text:style-name=""SectionBlue"">⚠ REGISTRO DIFERIDO (modo contingencia) — {EncodeForOdt(s.DeferredEntryReason ?? "")}</text:p>");
            }

            // Marco negro arriba/abajo del bloque, igual que el BorderTop/BorderBottom 1.5f
            // que envuelve el Column completo en el PDF -- el borde va en las celdas de la
            // primera y última fila (DemoCellTop/DemoCellBottom), no en la tabla (ver nota en
            // GenerateOdtStylesXml).
            sb.Append(@"<table:table table:name=""Demographics"" table:style-name=""DemoTable"">");
            sb.Append(@"<table:table-column table:style-name=""Col50""/>");
            sb.Append(@"<table:table-column table:style-name=""Col30""/>");
            sb.Append(@"<table:table-column table:style-name=""Col20""/>");
            
            // Row 1: Name, NHC, NASI
            sb.Append("<table:table-row>");
            sb.Append($@"<table:table-cell table:style-name=""DemoCellTop""><text:p text:style-name=""Label"">NOMBRE: <text:span text:style-name=""Value"">{EncodeForOdt(p?.FullName ?? "")}</text:span></text:p></table:table-cell>");
            sb.Append($@"<table:table-cell table:style-name=""DemoCellTop""><text:p text:style-name=""Label"">NHC: <text:span text:style-name=""Value"">{EncodeForOdt(p?.NHC ?? "")}</text:span></text:p></table:table-cell>");
            sb.Append($@"<table:table-cell table:style-name=""DemoCellTop""><text:p text:style-name=""Label"">NASI: <text:span text:style-name=""Value"">{EncodeForOdt(p?.NASI ?? "")}</text:span></text:p></table:table-cell>");
            sb.Append("</table:table-row>");

            // Row 2: Dates
            sb.Append("<table:table-row>");
            sb.Append($@"<table:table-cell><text:p text:style-name=""Label"">FECHA MUESTRA: <text:span text:style-name=""Value"">{(s != null ? _localTimeService.ToLocal(s.ReceptionDate).ToString("dd/MM/yyyy HH:mm") : "")}</text:span></text:p></table:table-cell>");
            sb.Append($@"<table:table-cell table:number-columns-spanned=""2""><text:p text:style-name=""Label"">FECHA INFORME: <text:span text:style-name=""Value"">{_localTimeService.ToLocal(report.ReportDate)?.ToString("dd/MM/yyyy")}</text:span></text:p></table:table-cell>");
            // La columna que cubre un table:number-columns-spanned se representa con
            // table:covered-table-cell, no con otra table:table-cell -- LibreOffice lo
            // tolera igual, pero el filtro de importación de Word es más estricto con el
            // esquema ODF y rechazaba el fichero entero por esto.
            sb.Append("<table:covered-table-cell/>");
            sb.Append("</table:table-row>");

            // Tipo de muestra (A-3): campo propio de la entidad, ya no la cadena cruda de
            // Diagnosis (que antes se volcaba sin limpiar el prefijo [TIPO: XX]).
            var tipoMuestra = s == null
                ? ""
                : s.SampleType == SampleType.Otros
                    ? (s.SampleTypeOther ?? "Otros")
                    : s.SampleType.ToDisplayName();

            // Row 3: Sample Number, Type, Request Number
            sb.Append("<table:table-row>");
            sb.Append($@"<table:table-cell><text:p text:style-name=""Label"">Nº MUESTRA: <text:span text:style-name=""Value"">{EncodeForOdt(s?.SampleNumber ?? "")}</text:span></text:p></table:table-cell>");
            sb.Append($@"<table:table-cell><text:p text:style-name=""Label"">TIPO DE MUESTRA: <text:span text:style-name=""Value"">{EncodeForOdt(tipoMuestra)}</text:span></text:p></table:table-cell>");
            sb.Append($@"<table:table-cell><text:p text:style-name=""Label"">Nº PETICIÓN: <text:span text:style-name=""Value"">{EncodeForOdt(r?.RequestNumber ?? "")}</text:span></text:p></table:table-cell>");
            sb.Append("</table:table-row>");

            // Row 4: Service, Solicitor
            sb.Append("<table:table-row>");
            sb.Append($@"<table:table-cell><text:p text:style-name=""Label"">SERVICIO: <text:span text:style-name=""Value"">{EncodeForOdt(r?.OriginService ?? "")}</text:span></text:p></table:table-cell>");
            sb.Append($@"<table:table-cell table:number-columns-spanned=""2""><text:p text:style-name=""Label"">SOLICITANTE: <text:span text:style-name=""Value"">{EncodeForOdt(r?.DoctorName ?? "")}</text:span></text:p></table:table-cell>");
            sb.Append("<table:covered-table-cell/>");
            sb.Append("</table:table-row>");

            // Row 5: Motivo (antes venía mezclado sin separar dentro de la celda de tipo).
            // La celda ya abarca las 3 columnas de la tabla (Col50+Col30+Col20): no hace
            // falta ninguna celda más detrás, ni cubierta ni normal -- las dos que había
            // sobraban del todo y también rompían el esquema para Word.
            sb.Append("<table:table-row>");
            sb.Append($@"<table:table-cell table:style-name=""DemoCellBottom"" table:number-columns-spanned=""3""><text:p text:style-name=""Label"">MOTIVO: <text:span text:style-name=""Value"">{EncodeForOdt(s?.Diagnosis ?? "")}</text:span></text:p></table:table-cell>");
            sb.Append("</table:table-row>");

            sb.Append("</table:table>");

            // --- CONTENIDO ---
            
            // INFORME
            sb.Append($@"<text:p text:style-name=""TitleBlue"">INFORME</text:p>");
            if (!string.IsNullOrWhiteSpace(report.ReportBody))
            {
                sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(report.ReportBody)}</text:p>");
            }

            // MARCADORES (con encabezado de población en negrita si hay varios clones)
            if (!string.IsNullOrWhiteSpace(report.MarkersSummary))
            {
                sb.Append($@"<text:p text:style-name=""SectionBlue"">MARCADORES</text:p>");
                foreach (var linea in SplitLines(report.MarkersSummary))
                {
                    if (MarkerPopulations.IsLabel(linea))
                        sb.Append($@"<text:p text:style-name=""MonoText""><text:span text:style-name=""BoldInline"">{EncodeForOdt(linea)}</text:span></text:p>");
                    else
                        sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(linea)}</text:p>");
                }
            }
            
            // Texto Adicional (sin título)
            if (!string.IsNullOrWhiteSpace(report.AdditionalText))
            {
                sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(report.AdditionalText)}</text:p>");
            }

            // PANELES EMPLEADOS
            var tubosEmpleados = BuildTubosEmpleados(s, notaPanelManual);
            if (tubosEmpleados.Any() || !string.IsNullOrWhiteSpace(report.PanelsUsedText))
            {
                sb.Append($@"<text:p text:style-name=""SectionBlue"">PANELES EMPLEADOS</text:p>");

                if (tubosEmpleados.Any())
                {
                    // Un párrafo por tubo con su nota de alcance de acreditación. En ODT no hay
                    // columnas dentro de un párrafo monoespaciado, así que la nota va tras un
                    // separador en vez de alineada a la derecha como en el PDF; el dato es el
                    // mismo y el documento sigue siendo editable, que es para lo que se usa.
                    foreach (var (descripcion, nota, acreditado) in tubosEmpleados)
                    {
                        // Mismo parrafo y mismo cuerpo que la linea que acompaña (§9.1.a).
                        var marcado = declaracion.MarcarTubosNoAcreditados && !acreditado
                            ? descripcion + " " + Acreditacion.Simbolo
                            : descripcion;
                        var linea = string.IsNullOrWhiteSpace(nota)
                            ? EncodeForOdt(marcado)
                            : $"{EncodeForOdt(marcado)}   —   {EncodeForOdt(nota)}";
                        sb.Append($@"<text:p text:style-name=""MonoText"">{linea}</text:p>");
                    }
                }
                else
                {
                    // Estudios antiguos o informes redactados a mano: se conserva el texto libre.
                    sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(report.PanelsUsedText)}</text:p>");
                }

                // Trazabilidad de versión exacta (M-4), independiente del texto libre de arriba.
                // Solo paneles con algún tubo leído, por coherencia con PanelsUsedText: de otro
                // modo se declaraba la versión de paneles solicitados pero nunca empleados.
                var panelVersionsText = PanelVersionsTextFor(report);
                if (!string.IsNullOrWhiteSpace(panelVersionsText))
                {
                    // "GreyText" es un estilo de familia "text" (solo válido en un <text:span>);
                    // usarlo como text:style-name de un <text:p> no es válido en ODF y el
                    // párrafo caía al estilo por defecto (12pt), de ahí el tamaño de más.
                    sb.Append($@"<text:p text:style-name=""GreySmall"">Versión de panel: {EncodeForOdt(panelVersionsText)}</text:p>");
                }
            }

            // Equipo y software empleados (ISO 15189), desde la copia congelada del informe.
            // Fuera del bloque de paneles: debe constar aunque el estudio no tenga paneles.
            foreach (var (etiqueta, valor) in BuildEquipoEmpleado(report))
            {
                sb.Append($@"<text:p text:style-name=""GreySmall"">{EncodeForOdt(etiqueta)}: {EncodeForOdt(valor)}</text:p>");
            }

            // LIMITACIONES (F-4): la salvedad de recepción debe constar en el informe (cl. 7.4).
            // Solo para "con salvedad" -- el rechazo tiene su propio apartado más abajo.
            if (s?.ReceptionStatus == ReceptionStatus.ConSalvedad && !string.IsNullOrWhiteSpace(s.ReceptionCaveatForReport))
            {
                sb.Append($@"<text:p text:style-name=""SectionBlue"">LIMITACIONES</text:p>");
                sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(s!.ReceptionCaveatForReport!)}</text:p>");
            }

            // MUESTRA RECHAZADA PREANALÍTICAMENTE (cl. 7.4): documenta el rechazo, su motivo y,
            // si consta, que se notificó al peticionario.
            if (s?.ReceptionStatus == ReceptionStatus.Rechazada)
            {
                sb.Append($@"<text:p text:style-name=""SectionBlue"">MUESTRA RECHAZADA PREANALÍTICAMENTE</text:p>");
                foreach (var motivo in ReceptionIssueLines(s))
                    sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(motivo)}</text:p>");
                if (s.RequesterNotified)
                {
                    var notif = "Peticionario notificado." + (!string.IsNullOrWhiteSpace(s.NotificationNotes) ? " " + s.NotificationNotes : "");
                    sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(notif)}</text:p>");
                }
            }

            // CONCLUSIÓN (con la cuantificación y las limitaciones analíticas debajo)
            var cuantificacionOdt = BuildQuantificationLine(report);
            var limitacionesOdt = AnalyticalLimitationsFor(report);
            if (!string.IsNullOrWhiteSpace(report.Conclusions) || cuantificacionOdt != null || limitacionesOdt.Any())
            {
                sb.Append($@"<text:p text:style-name=""SectionBlue"">CONCLUSIÓN</text:p>");
                if (!string.IsNullOrWhiteSpace(report.Conclusions))
                {
                    var conclusion = declaracion.MarcarConclusion
                        ? report.Conclusions!.TrimEnd() + " " + Acreditacion.Simbolo
                        : report.Conclusions;
                    sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(conclusion)}</text:p>");
                }
                foreach (var limitacion in limitacionesOdt)
                    sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(limitacion)}</text:p>");
                if (cuantificacionOdt != null)
                {
                    // Línea en blanco entre la cuantificación y lo que tenga encima, sea la
                    // conclusión, las frases de calidad o las dos.
                    if (!string.IsNullOrWhiteSpace(report.Conclusions) || limitacionesOdt.Any())
                        sb.Append(@"<text:p text:style-name=""MonoText"" />");
                    sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(cuantificacionOdt)}</text:p>");
                }
            }

            // AVISOS Y MUESTRA EXCEDENTE (con separación de 5 líneas antes si hay alguno)
            if (report.HasCriticalValueAlert || report.HasBiobank || report.HasGenomics || report.HasNgs)
            {
                for (int i = 0; i < 5; i++)
                {
                    sb.Append(@"<text:p text:style-name=""MonoText"" />");
                }

                if (report.HasCriticalValueAlert)
                {
                    sb.Append($@"<text:p text:style-name=""MonoText""><text:span text:style-name=""Label"">Aviso de valor crítico a/fecha: </text:span>{EncodeForOdt(report.CriticalValueText ?? "")}</text:p>");
                }
                if (report.HasBiobank)
                {
                    var extra = !string.IsNullOrWhiteSpace(report.BiobankText) ? " " + report.BiobankText : "";
                    sb.Append($@"<text:p text:style-name=""MonoText""><text:span text:style-name=""Label"">Muestra enviada a Biobanco</text:span>{EncodeForOdt(extra)}</text:p>");
                }
                if (report.HasGenomics)
                {
                    var extra = !string.IsNullOrWhiteSpace(report.GenomicsText) ? " " + report.GenomicsText : "";
                    sb.Append($@"<text:p text:style-name=""MonoText""><text:span text:style-name=""Label"">Muestra enviada a Medicina Xenómica</text:span>{EncodeForOdt(extra)}</text:p>");
                }
                if (report.HasNgs)
                {
                    var extra = !string.IsNullOrWhiteSpace(report.NgsText) ? " " + report.NgsText : "";
                    sb.Append($@"<text:p text:style-name=""MonoText""><text:span text:style-name=""Label"">Muestra remitida para estudio NGS</text:span>{EncodeForOdt(extra)}</text:p>");
                }
            }

            // Footer
            sb.Append("<text:p text:style-name=\"Separator\" />");
            sb.Append(@"<text:p text:style-name=""Label"">Validado por:</text:p>");
            if (!string.IsNullOrWhiteSpace(report.SelectedSignatures))
            {
                var facs = report.SelectedSignatures.Contains("|")
                    ? report.SelectedSignatures.Split('|', StringSplitOptions.RemoveEmptyEntries)
                    : report.SelectedSignatures.Split(',', StringSplitOptions.RemoveEmptyEntries);
                
                sb.Append("<table:table>");
                sb.Append($@"<table:table-column table:number-columns-repeated=""{facs.Length}"" />");
                
                sb.Append("<table:table-row>");
                foreach (var fac in facs)
                {
                    sb.Append($@"<table:table-cell table:style-name=""SigCell""><text:p text:style-name=""Label""><text:span text:style-name=""SmallValue"">{EncodeForOdt(fac.Trim())}</text:span></text:p></table:table-cell>");
                }
                sb.Append("</table:table-row>");

                sb.Append("<table:table-row>");
                foreach (var fac in facs)
                {
                    sb.Append($@"<table:table-cell table:style-name=""SigCell""><text:p text:style-name=""SmallValue"">F.E.A. Hematología</text:p></table:table-cell>");
                }
                sb.Append("</table:table-row>");
                sb.Append("</table:table>");

                var saveDate = _localTimeService.ToLocal(report.UpdatedAtUtc ?? report.CreatedAtUtc);
                sb.Append($@"<text:p text:style-name=""SmallValue"">Fecha de informe: {saveDate:dd-MM-yyyy, HH:mm}</text:p>");
            }

            // --- ACREDITACION ENAC (CEA-ENAC-01 Rev. 32) ---
            // Al final del cuerpo del informe, que en un ODT (texto corrido, sin pie de pagina
            // repetido) es "la parte inferior del documento" del §6.2.c. Va antes de ESTUDIOS
            // PREVIOS porque ese anexo arranca en hoja nueva y no forma parte del informe.
            //
            // Estilo EnacText, cuerpo 10: el §10.2 exige el mismo tamaño que el cuerpo del
            // documento, de modo que no puede ir en SmallValue como el resto del pie.
            if (!declaracion.EstaVacia)
            {
                sb.Append("<text:p text:style-name=\"Separator\" />");
                if (declaracion.HayReferencia)
                {
                    sb.Append($@"<text:p text:style-name=""EnacText"">{EncodeForOdt($"Informe emitido por: {declaracion.Titular}")}</text:p>");
                    sb.Append($@"<text:p text:style-name=""EnacText"">{EncodeForOdt(declaracion.Referencia)}</text:p>");
                }
                if (declaracion.Leyenda.Length > 0)
                    sb.Append($@"<text:p text:style-name=""EnacText"">{EncodeForOdt(declaracion.Leyenda)}</text:p>");
            }

            // ESTUDIOS PREVIOS (F-9): tras conclusión y firmas -- en ODT (sin concepto de
            // página/pie repetido) eso significa ser lo último del documento, con un salto
            // de página delante para que empiece en hoja nueva.
            if (previousStudies.Any())
            {
                sb.Append(@"<text:p text:style-name=""PageBreakBefore"">ESTUDIOS PREVIOS</text:p>");

                foreach (var h in previousStudies)
                {
                    var dateStr = h.ReceivedAtUtc.HasValue ? _localTimeService.ToLocal(h.ReceivedAtUtc.Value).ToString("dd/MM/yyyy") : "—";
                    sb.Append($@"<text:p text:style-name=""PrevStudyHeader"">{EncodeForOdt($"{dateStr}   {h.SampleNumber} {h.SampleType.ToCode()}")}</text:p>");

                    if (report.ShowPreviousMotivo && !string.IsNullOrWhiteSpace(h.Diagnosis))
                        sb.Append($@"<text:p text:style-name=""MonoText""><text:span text:style-name=""BoldInline"">Motivo de solicitud: </text:span>{EncodeForOdt(h.Diagnosis)}</text:p>");

                    if (report.ShowPreviousReportBody && !string.IsNullOrWhiteSpace(h.ReportBody))
                        sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(h.ReportBody)}</text:p>");

                    if (report.ShowPreviousMarkers && !string.IsNullOrWhiteSpace(h.MarkersSummary))
                        sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(h.MarkersSummary)}</text:p>");

                    if (report.ShowPreviousAdditionalText && !string.IsNullOrWhiteSpace(h.AdditionalText))
                        sb.Append($@"<text:p text:style-name=""MonoText"">{EncodeForOdt(h.AdditionalText)}</text:p>");

                    if (report.ShowPreviousConclusions && !string.IsNullOrWhiteSpace(h.Conclusions))
                        sb.Append($@"<text:p text:style-name=""MonoText""><text:span text:style-name=""BoldInline"">Conclusión: </text:span>{EncodeForOdt(h.Conclusions)}</text:p>");

                    sb.Append(@"<text:p text:style-name=""MonoText"" />");
                }
            }

            sb.Append("</office:text></office:body></office:document-content>");
            return sb.ToString();
        }

        private string EncodeForOdt(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return "";

            // 1. Basic HTML Encoding
            string encoded = WebUtility.HtmlEncode(input);

            // 2. Handle NewLines
            encoded = encoded.Replace("\n", "<text:line-break />");

            // 3. Handle Tabs
            encoded = encoded.Replace("\t", "<text:tab />");

            // 4. Handle multiple spaces (ODT requires <text:s text:c="count" /> for more than 1 space)
            // We find any sequence of 2 or more spaces
            encoded = Regex.Replace(encoded, @"  +", match => 
            {
                int count = match.Length - 1; 
                return " <text:s text:c=\"" + count + "\" />";
            });

            return encoded;
        }
        private string GenerateOdtStylesXml()
        {
            return @"<?xml version=""1.0"" encoding=""UTF-8""?>
<office:document-styles xmlns:office=""urn:oasis:names:tc:opendocument:xmlns:office:1.0"" xmlns:style=""urn:oasis:names:tc:opendocument:xmlns:style:1.0"" xmlns:text=""urn:oasis:names:tc:opendocument:xmlns:text:1.0"" xmlns:fo=""urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0"" xmlns:table=""urn:oasis:names:tc:opendocument:xmlns:table:1.0"" xmlns:svg=""urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0"">
  <office:styles>
    <style:style style:name=""Header1"" style:family=""paragraph"">
      <style:paragraph-properties fo:margin-top=""0cm"" fo:margin-bottom=""0cm"" fo:text-align=""center""/>
      <style:text-properties fo:font-size=""11pt"" fo:font-weight=""bold"" fo:color=""#334155""/>
    </style:style>
    <style:style style:name=""Header2"" style:family=""paragraph"">
      <style:paragraph-properties fo:margin-top=""0cm"" fo:margin-bottom=""0.2cm"" fo:text-align=""center""/>
      <style:text-properties fo:font-size=""9pt"" fo:font-weight=""bold"" fo:color=""#64748b""/>
    </style:style>
    <style:style style:name=""GreyText"" style:family=""text"">
      <style:text-properties fo:color=""#64748b"" fo:font-size=""8pt""/>
    </style:style>
    <style:style style:name=""Separator"" style:family=""paragraph"">
      <style:paragraph-properties fo:margin-top=""0.2cm"" fo:margin-bottom=""0.2cm"" fo:border-bottom=""0.5pt solid #cbd5e1""/>
    </style:style>
    <style:style style:name=""Label"" style:family=""paragraph"">
      <style:text-properties fo:font-size=""9pt"" fo:font-weight=""bold"" fo:color=""#1e293b""/>
    </style:style>
    <style:style style:name=""Value"" style:family=""text"">
      <style:text-properties fo:font-weight=""normal"" fo:color=""#334155""/>
    </style:style>
    <style:style style:name=""SmallValue"" style:family=""paragraph"">
      <style:text-properties fo:font-size=""8pt"" fo:color=""#334155""/>
    </style:style>
    <style:style style:name=""SectionBlue"" style:family=""paragraph"">
      <style:paragraph-properties fo:margin-top=""0.4cm"" fo:margin-bottom=""0.1cm""/>
      <style:text-properties fo:font-size=""10pt"" fo:font-weight=""bold"" fo:color=""#2563eb"" fo:text-transform=""uppercase""/>
    </style:style>
    <style:style style:name=""TitleBlue"" style:family=""paragraph"">
      <style:paragraph-properties fo:margin-top=""0.4cm"" fo:margin-bottom=""0.3cm""/>
      <style:text-properties fo:font-size=""14pt"" fo:font-weight=""bold"" fo:color=""#6D9EEB""/>
    </style:style>
    <style:style style:name=""GreySmall"" style:family=""paragraph"">
      <style:paragraph-properties fo:margin-top=""0cm"" fo:margin-bottom=""0.4cm""/>
      <style:text-properties fo:font-size=""8pt"" fo:color=""#64748b""/>
    </style:style>
    <!-- Acreditacion ENAC. Cuerpo 10 y color normal a proposito: el §10.2 de CEA-ENAC-01
         exige la frase en el mismo tamaño de letra que el usado en el cuerpo del documento,
         asi que NO puede usar GreySmall ni SmallValue como el resto del pie. -->
    <style:style style:name=""EnacText"" style:family=""paragraph"">
      <style:paragraph-properties fo:margin-top=""0cm"" fo:margin-bottom=""0cm""/>
      <style:text-properties fo:font-size=""10pt"" fo:color=""#1e293b""/>
    </style:style>
    <style:style style:name=""MonoText"" style:family=""paragraph"">
      <style:paragraph-properties fo:margin-left=""0.5cm""/>
      <style:text-properties fo:font-name=""Courier New"" fo:font-size=""9pt"" fo:color=""#334155""/>
    </style:style>
    <!-- Estudios previos (F-9). PageBreakBefore y PrevStudyHeader son de familia paragraph
         (van en text:p); BoldInline es de familia text (solo va en text:span dentro de un
         text:p). No mezclar: es la misma regla que rompió el ODT en un bug ya corregido
         antes en este fichero (GreyText/GreySmall). -->
    <style:style style:name=""PageBreakBefore"" style:family=""paragraph"">
      <style:paragraph-properties fo:break-before=""page"" fo:margin-top=""0.4cm"" fo:margin-bottom=""0.3cm""/>
      <style:text-properties fo:font-size=""14pt"" fo:font-weight=""bold"" fo:color=""#6D9EEB""/>
    </style:style>
    <style:style style:name=""PrevStudyHeader"" style:family=""paragraph"">
      <style:paragraph-properties fo:margin-top=""0.3cm"" fo:margin-bottom=""0.1cm""/>
      <style:text-properties fo:font-size=""10pt"" fo:font-weight=""bold"" fo:color=""#1e293b""/>
    </style:style>
    <style:style style:name=""BoldInline"" style:family=""text"">
      <style:text-properties fo:font-weight=""bold""/>
    </style:style>
    <style:style style:name=""AlignCenter"" style:family=""paragraph""><style:paragraph-properties fo:text-align=""center""/></style:style>
    <style:style style:name=""AlignRight"" style:family=""paragraph""><style:paragraph-properties fo:text-align=""end""/></style:style>
    <style:style style:name=""AlignLeft"" style:family=""paragraph""><style:paragraph-properties fo:text-align=""start""/></style:style>
    
    <!-- Tabla anclada a la izquierda y con ancho explícito (16,8 cm = suma de sus tres
         columnas): sin table:align algunos programas la centran dentro del área de texto,
         lo que descuadraba la cabecera respecto al resto del documento. -->
    <style:style style:name=""DemoTable"" style:family=""table"">
      <style:table-properties style:width=""16.8cm"" table:align=""left"" fo:margin-left=""0cm""/>
    </style:style>
    <!-- Table Column Widths -->
    <style:style style:name=""Col50"" style:family=""table-column"">
      <style:table-column-properties style:column-width=""8.4cm""/>
    </style:style>
    <style:style style:name=""Col30"" style:family=""table-column"">
      <style:table-column-properties style:column-width=""5.0cm""/>
    </style:style>
    <style:style style:name=""Col20"" style:family=""table-column"">
      <style:table-column-properties style:column-width=""3.4cm""/>
    </style:style>
    <style:style style:name=""Col33"" style:family=""table-column"">
      <style:table-column-properties style:column-width=""5.6cm""/>
    </style:style>

    <!-- Marco negro que enmarca el bloque de datos demográficos, igual que en el PDF
         (BorderTop/BorderBottom 1.5f sobre el Column completo). fo:border-top y fo:border-bottom
         no son atributos válidos de style:table-properties según el esquema ODF, solo de
         table-cell-properties. LibreOffice toleraba tenerlos puestos en la tabla, pero el
         filtro de Word los ignoraba y no salía ningún borde. El borde debe ir en las celdas
         de la primera y última fila. -->
    <style:style style:name=""DemoCellTop"" style:family=""table-cell"">
      <style:table-cell-properties fo:border-top=""1.5pt solid #000000"" fo:padding-top=""0.2cm""/>
    </style:style>
    <style:style style:name=""DemoCellBottom"" style:family=""table-cell"">
      <style:table-cell-properties fo:border-bottom=""1.5pt solid #000000"" fo:padding-bottom=""0.2cm""/>
    </style:style>
    <!-- Separación entre firmantes: sin esto las columnas de la tabla de firmas quedan
         pegadas unas a otras (el PDF usa Row con RelativeItem, que ya deja hueco entre sí). -->
    <style:style style:name=""SigCell"" style:family=""table-cell"">
      <style:table-cell-properties fo:padding-right=""0.6cm""/>
    </style:style>
  </office:styles>

  <!-- Definición de página. Sin ella cada programa aplicaba sus márgenes por defecto:
       con los de Word (2,54 cm) el área de texto queda en 15,9 cm, menos que los 17 cm
       que suman las columnas de la tabla de datos, y el bloque se desbordaba hacia la
       derecha. Con A4 y márgenes de 2 cm el área es de 17 cm y la tabla (16,8 cm) entra
       con holgura, igual en Word que en LibreOffice. -->
  <office:automatic-styles>
    <style:page-layout style:name=""PL1"">
      <style:page-layout-properties fo:page-width=""21cm"" fo:page-height=""29.7cm""
        style:print-orientation=""portrait""
        fo:margin-top=""2cm"" fo:margin-bottom=""2cm"" fo:margin-left=""2cm"" fo:margin-right=""2cm""/>
    </style:page-layout>
  </office:automatic-styles>
  <office:master-styles>
    <style:master-page style:name=""Standard"" style:page-layout-name=""PL1""/>
  </office:master-styles>
</office:document-styles>";
        }

        private string GenerateOdtMetaXml()
        {
            return @"<?xml version=""1.0"" encoding=""UTF-8""?>
<office:document-meta xmlns:office=""urn:oasis:names:tc:opendocument:xmlns:office:1.0"" xmlns:dc=""http://purl.org/dc/elements/1.1/"" xmlns:meta=""urn:oasis:names:tc:opendocument:xmlns:meta:1.0"">
  <office:meta>
    <dc:title>Informe MiniLIS</dc:title>
    <dc:creator>MiniLIS Suite</dc:creator>
    <dc:date>" + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + @"</dc:date>
  </office:meta>
</office:document-meta>";
        }

        /// <summary>PDF de revisión por la dirección (F-1): portada, resumen de todos los
        /// indicadores con objetivo/valor/cumplimiento, desgloses y nota metodológica. Los datos
        /// ya vienen calculados (DocumentService no conoce IQualityIndicatorService); esto solo
        /// compone el documento.</summary>
        public async Task<byte[]> GenerateQualityReviewPdfAsync(QualityReviewData data)
        {
            var logoBase64 = await _masterService.GetSettingAsync("Header:LogoBase64");
            var headerLine1 = await _masterService.GetSettingAsync("Header:Line1") ?? "LABORATORIO DE HEMATOLOGÍA";
            var headerLine2 = await _masterService.GetSettingAsync("Header:Line2") ?? "CITOMETRÍA DE FLUJO";
            var titleColor = "#6D9EEB";

            var doc = Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(1.5f, Unit.Centimetre);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(x => x.FontSize(9).FontFamily(Fonts.Arial));

                    page.Header().Column(headerCol =>
                    {
                        if (!string.IsNullOrEmpty(logoBase64))
                        {
                            try
                            {
                                var bytes = Convert.FromBase64String(logoBase64);
                                headerCol.Item().Width(120).Image(bytes);
                            }
                            catch { }
                        }
                        headerCol.Item().PaddingTop(4).Text(headerLine1).FontSize(10).FontColor(Colors.Grey.Medium);
                        headerCol.Item().Text(headerLine2).FontSize(10).FontColor(Colors.Grey.Medium);
                        headerCol.Item().PaddingTop(10).BorderBottom(1.5f).BorderColor(Colors.Black).PaddingBottom(4)
                            .Text("REVISIÓN POR LA DIRECCIÓN — CUADRO DE INDICADORES DE CALIDAD").FontSize(13).Bold();
                        headerCol.Item().PaddingTop(4).Text($"Periodo: {data.Desde:dd/MM/yyyy} — {data.Hasta:dd/MM/yyyy}").FontSize(9);
                        headerCol.Item().Text($"Filtros aplicados: {data.FiltrosAplicados}").FontSize(9);
                        headerCol.Item().Text($"Generado: {DateTime.UtcNow:dd/MM/yyyy HH:mm} UTC").FontSize(8).FontColor(Colors.Grey.Medium);
                    });

                    page.Content().PaddingVertical(10).Column(col =>
                    {
                        foreach (var row in data.Rows)
                        {
                            col.Item().PaddingTop(10).Column(ind =>
                            {
                                ind.Item().Text(t =>
                                {
                                    t.Span($"{row.Code} — {row.Name}").FontSize(11).FontColor(titleColor).Bold();
                                });
                                if (!string.IsNullOrWhiteSpace(row.Definition))
                                {
                                    ind.Item().Text(row.Definition).FontSize(8).Italic().FontColor(Colors.Grey.Darken1);
                                }
                                ind.Item().PaddingTop(2).Row(r =>
                                {
                                    r.RelativeItem(2).Text(t => { t.Span("Valor del periodo: ").Bold(); t.Span(row.ValueLabel); });
                                    r.RelativeItem(1).Text(t => { t.Span("Objetivo: ").Bold(); t.Span(row.TargetLabel); });
                                    r.RelativeItem(1).Text(t => { t.Span("Cumplimiento: ").Bold(); t.Span(row.ComplianceLabel); });
                                });

                                if (row.Breakdown.Any())
                                {
                                    ind.Item().PaddingTop(2).Text("Desglose:").FontSize(8).Bold();
                                    foreach (var b in row.Breakdown.Take(10))
                                    {
                                        ind.Item().Text($"  · {b.Label}: {b.Count}").FontSize(8);
                                    }
                                }

                                if (row.OpenCases.Any())
                                {
                                    ind.Item().PaddingTop(2).Text($"Casos abiertos ({row.OpenCases.Count}), no incluidos en el TAT:").FontSize(8).Bold();
                                    foreach (var oc in row.OpenCases.Take(10))
                                    {
                                        ind.Item().Text($"  · {oc.SampleNumber} — {oc.AgeHours:0.#} h de antigüedad").FontSize(8);
                                    }
                                }
                            });
                        }

                        col.Item().PaddingTop(20).BorderTop(1).BorderColor(Colors.Grey.Lighten1).PaddingTop(10).Column(nota =>
                        {
                            nota.Item().Text("NOTA METODOLÓGICA").FontSize(11).Bold();
                            nota.Item().PaddingTop(4).Text(
                                "Mediana y percentil 90 (nunca la media): la media se distorsiona con los atípicos, " +
                                "una muestra olvidada un mes desplaza el indicador entero. Método de percentil: " +
                                "\"rango más cercano\" — ceil(P/100 × N) sobre la serie ordenada ascendentemente " +
                                "(PercentileCalculator.NearestRank). Casos abiertos (recibidos pero no validados) se " +
                                "reportan aparte de los TAT, nunca ocultos ni mezclados. Exclusiones: las muestras " +
                                "rechazadas en recepción y las anuladas se excluyen del cálculo de TAT (no llegan a " +
                                "validarse) pero sí cuentan en los indicadores de rechazo (PCT-RECHAZO, PCT-SALVEDAD). " +
                                "Todas las marcas temporales son horas naturales en UTC, convertidas a hora local solo " +
                                "para presentación. Los indicadores miden el proceso del laboratorio (tiempos, " +
                                "rechazos, actividad), nunca el resultado clínico del paciente."
                            ).FontSize(8);
                        });
                    });

                    page.Footer().AlignRight().Text(x =>
                    {
                        x.Span("Página ").FontSize(8).FontColor(Colors.Grey.Medium);
                        x.CurrentPageNumber().FontSize(8).FontColor(Colors.Grey.Medium);
                        x.Span(" / ").FontSize(8).FontColor(Colors.Grey.Medium);
                        x.TotalPages().FontSize(8).FontColor(Colors.Grey.Medium);
                    });
                });
            });

            return doc.GeneratePdf();
        }

        /// <summary>Salida a papel del modo contingencia (F-8): la lista de trabajo pendiente
        /// (F-3) tal como está en el momento de generarla, con todos los datos necesarios para
        /// seguir trabajando en papel si el sistema cae.</summary>
        public Task<byte[]> GenerateContingencyPendingListPdfAsync(WorklistBoard board)
        {
            var doc = Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(1.5f, Unit.Centimetre);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(x => x.FontSize(9).FontFamily(Fonts.Arial));

                    page.Header().Column(headerCol =>
                    {
                        headerCol.Item().Text("MODO CONTINGENCIA — LISTA DE TRABAJO PENDIENTE").FontSize(14).Bold();
                        headerCol.Item().Text($"Generado: {DateTime.UtcNow:dd/MM/yyyy HH:mm} UTC").FontSize(8).FontColor(Colors.Grey.Medium);
                        headerCol.Item().PaddingTop(4).BorderBottom(1).BorderColor(Colors.Black);
                    });

                    page.Content().PaddingVertical(10).Column(col =>
                    {
                        void Section(string title, IEnumerable<WorklistItem> items)
                        {
                            var list = items.ToList();
                            col.Item().PaddingTop(10).Text($"{title} ({list.Count})").FontSize(11).Bold();
                            if (!list.Any())
                            {
                                col.Item().Text("— ninguna —").FontSize(9).Italic().FontColor(Colors.Grey.Medium);
                                return;
                            }
                            foreach (var item in list)
                            {
                                col.Item().Row(r =>
                                {
                                    r.RelativeItem(2).Text(item.SampleNumber).FontSize(9).Bold();
                                    r.RelativeItem(1).Text(item.SampleType.ToDisplayName()).FontSize(9);
                                    r.RelativeItem(3).Text(item.Panels.Any() ? string.Join(", ", item.Panels) : "—").FontSize(9);
                                    r.RelativeItem(1).Text($"{item.AgeHours:0.#} h").FontSize(9);
                                });
                            }
                        }

                        Section("Pendiente de adquirir", board.PendienteAdquirir);
                        Section("Adquisición parcial", board.AdquisicionParcial);
                        Section("Pendiente de analizar", board.PendienteAnalizar);
                        Section("En redacción", board.EnRedaccion);
                        Section("Pendiente de envío", board.PendienteEnvio);
                    });

                    page.Footer().AlignRight().Text(x =>
                    {
                        x.Span("Página ").FontSize(8);
                        x.CurrentPageNumber().FontSize(8);
                        x.Span(" / ").FontSize(8);
                        x.TotalPages().FontSize(8);
                    });
                });
            });

            return Task.FromResult(doc.GeneratePdf());
        }

        /// <summary>Hojas de registro manual en blanco con el número ya impreso (F-8), una
        /// página por número del bloque, cada una con su código de barras (reutiliza
        /// Code128Encoder de F-5) para poder pegar o escanear directamente.</summary>
        public Task<byte[]> GenerateBlankRegistrationSheetsPdfAsync(List<string> sampleNumbers)
        {
            var doc = Document.Create(container =>
            {
                foreach (var number in sampleNumbers)
                {
                    container.Page(page =>
                    {
                        page.Size(PageSizes.A5);
                        page.Margin(1.2f, Unit.Centimetre);
                        page.DefaultTextStyle(x => x.FontSize(10).FontFamily(Fonts.Arial));

                        page.Content().Column(col =>
                        {
                            col.Item().AlignCenter().Text(number).FontSize(24).Bold();

                            var widths = Code128Encoder.EncodeToModuleWidths(number);
                            var totalModules = widths.Sum();
                            var svg = new StringBuilder();
                            svg.Append($"<svg width=\"{totalModules * 2}\" height=\"60\" viewBox=\"0 0 {totalModules} 1\" preserveAspectRatio=\"none\" xmlns=\"http://www.w3.org/2000/svg\">");
                            double x = 0; var isBar = true;
                            foreach (var w in widths)
                            {
                                if (isBar) svg.Append($"<rect x=\"{x}\" y=\"0\" width=\"{w}\" height=\"1\" fill=\"black\"/>");
                                x += w; isBar = !isBar;
                            }
                            svg.Append("</svg>");
                            col.Item().AlignCenter().Height(50).Svg(svg.ToString());

                            col.Item().PaddingTop(20).Text("REGISTRO MANUAL — MODO CONTINGENCIA").FontSize(11).Bold();
                            col.Item().PaddingTop(4).Text("Cumplimentar y transcribir a MiniLIS mediante registro diferido al recuperar el sistema.").FontSize(8).Italic();

                            string[] fields = { "NHC / NASI:", "Nombre y apellidos:", "Tipo de muestra (SP/MO/LCR/Otros):", "Fecha y hora de recepción real:", "Servicio solicitante:", "Médico solicitante:", "Motivo:", "Paneles solicitados:", "Registrado por:" };
                            foreach (var field in fields)
                            {
                                col.Item().PaddingTop(10).Text(field).FontSize(9);
                                col.Item().PaddingTop(14).BorderBottom(1).BorderColor(Colors.Grey.Medium);
                            }
                        });
                    });
                }
            });

            return Task.FromResult(doc.GeneratePdf());
        }

        /// <summary>
        /// Tubos realmente leídos del estudio, con la nota de su definición de panel a la
        /// derecha. Esa nota es la que declara el alcance de acreditación de cada prueba
        /// («Acreditado ISO 15189», «Fuera del alcance…»), exigible en el informe.
        ///
        /// Se resuelve desde los datos y NO desde PanelsUsedText, que es texto libre editable:
        /// una declaración de alcance de acreditación no puede depender de que nadie borre una
        /// línea, ni quedarse obsoleta como ya pasó con el listado (ver CHANGELOG v2.5.0).
        ///
        /// El texto se traslada tal cual, sin interpretarlo: MiniLIS documenta lo que el
        /// laboratorio escribió en la definición del panel, no decide qué está acreditado.
        /// </summary>

        /// <summary>
        /// Equipo y software con que se obtuvo el resultado, para el pie del informe.
        /// ISO 15189 obliga a poder identificar el equipo empleado en cada examen; en
        /// citometria el resultado depende ademas del software de adquisicion y del de
        /// analisis, cuyas versiones son un disparador de revalidacion.
        ///
        /// Sale de la copia congelada del informe, no del catalogo: el catalogo se edita en
        /// cuanto se actualiza un software, y sin congelar, un informe antiguo declararia
        /// retroactivamente una version que no se uso.
        /// </summary>
        private static List<(string Etiqueta, string Valor)> BuildEquipoEmpleado(SampleReport r)
        {
            var filas = new List<(string, string)>();
            if (!string.IsNullOrWhiteSpace(r.EquipmentCytometer))
                filas.Add(("Citómetro", r.EquipmentCytometer.Trim()));
            if (!string.IsNullOrWhiteSpace(r.EquipmentAcquisitionSoftware))
                filas.Add(("Software de adquisición", r.EquipmentAcquisitionSoftware.Trim()));
            if (!string.IsNullOrWhiteSpace(r.EquipmentAnalysisSoftware))
                filas.Add(("Software de análisis", r.EquipmentAnalysisSoftware.Trim()));
            return filas;
        }

        /// <summary>
        /// Versiones de panel empleadas: las de los paneles no anulados con algún tubo leído y
        /// no anulado. Solo se calcula con los datos actuales mientras el informe no está
        /// validado; al validar se congela en SampleReport.PanelVersionsText (v4) y a partir de
        /// ahí se imprime ese texto, de modo que reimprimir un informe emitido da siempre lo
        /// mismo aunque cambie el formato de versión o se anule algo después.
        /// </summary>
        /// <summary>
        /// Línea de versiones de panel del informe. Declara la versión empleada de cada panel
        /// del que se haya leído algún tubo y, si no se ejecutó entero, <b>dice que es parcial y
        /// cuáles se hicieron</b>: «LEUCEMIA-AGUDA · v2.0 (parcial: T1, T3)».
        ///
        /// Antes declaraba la versión sin más en cuanto se leía un tubo, de modo que un estudio
        /// de dos tubos de cuatro se presentaba como el panel acreditado completo. Da igual cómo
        /// se haya llegado a ejecutar solo una parte —eligiendo los tubos al registrar, o
        /// justificando después los que no se hicieron—: lo que se declara es lo que se hizo.
        ///
        /// Los tubos opcionales de la versión no cuentan para decidir si está completo: no
        /// hacerlos es lo normal, no una ejecución parcial.
        /// </summary>
        public static string ComputePanelVersionsText(Sample? sample)
            => string.Join(", ", sample?.Panels
                .Where(sp => !sp.IsVoided && sp.PanelVersion != null && sp.Tubes.Any(t => t.IsRead && !t.IsVoided))
                .OrderBy(sp => sp.DisplayOrder)
                .Select(DescribePanelVersion) ?? Enumerable.Empty<string>());

        private static string DescribePanelVersion(SamplePanel sp)
        {
            var codigo = sp.PanelVersion!.DisplayCode;

            var ejecutados = sp.Tubes.Where(t => t.IsRead && !t.IsVoided)
                                     .Select(t => t.TubeNumber)
                                     .Distinct().OrderBy(n => n).ToList();
            var esperados = sp.PanelVersion.Tubes.Where(t => !t.IsOptional)
                                                .Select(t => t.TubeNumber)
                                                .Distinct().ToHashSet();

            // Sin la definición de la versión cargada no se puede afirmar que falte nada: se
            // declara como siempre antes que arriesgar un "(parcial)" falso.
            if (esperados.Count == 0 || esperados.All(ejecutados.Contains)) return codigo;

            return $"{codigo} (parcial: {string.Join(", ", ejecutados.Select(n => "T" + n))})";
        }

        public static string PanelVersionsTextFor(SampleReport report)
            => report.IsFinalized && !string.IsNullOrWhiteSpace(report.PanelVersionsText)
                ? report.PanelVersionsText!
                : ComputePanelVersionsText(report.Sample);

        // --- Acreditacion ENAC (v4.12, CEA-ENAC-01 Rev. 32) ---------------------------
        /// <summary>Nº de expediente de acreditacion. Sin el no se imprime referencia alguna.</summary>
        public const string EnacNumberKey = "Enac:AccreditationNumber";

        /// <summary>Titular literal del certificado de acreditacion (§6.2.a): debe coincidir
        /// exactamente con el que figura en el certificado, que puede no ser el rotulo del
        /// encabezado.</summary>
        public const string EnacHolderKey = "Enac:Holder";

        /// <summary>Acreditacion suspendida (§6.3.c): retira la referencia y advierte.</summary>
        public const string EnacSuspendedKey = "Enac:Suspended";

        /// <summary>Qué declara este informe sobre la acreditacion. Se resuelve desde los tubos
        /// realmente impresos, nunca desde texto configurable.</summary>
        private async Task<DeclaracionAcreditacion> DeclaracionAsync(IEnumerable<bool> tubosAcreditados)
            => Acreditacion.Para(
                await _masterService.GetSettingAsync(EnacNumberKey),
                await _masterService.GetSettingAsync(EnacHolderKey),
                string.Equals(await _masterService.GetSettingAsync(EnacSuspendedKey), "true",
                              StringComparison.OrdinalIgnoreCase),
                tubosAcreditados);

        /// <summary>Clave del ajuste con la frase que acompaña a los tubos de un panel escrito
        /// a mano. Configurable porque la redacción exacta la fija el laboratorio.</summary>
        public const string CustomPanelScopeNoteKey = "Report:CustomPanelScopeNote";

        public const string DefaultCustomPanelScopeNote = "Ensayo no incluido en el alcance de acreditación.";

        /// <summary>Nota configurada o, si está sin poner o en blanco, la de fábrica. Borrar el
        /// texto en Configuración no debe dejar la columna vacía en el informe, que no
        /// distinguiría «no aplica» de «nadie la escribió».</summary>
        private async Task<string> CustomPanelScopeNoteAsync()
        {
            var nota = await _masterService.GetSettingAsync(CustomPanelScopeNoteKey);
            return string.IsNullOrWhiteSpace(nota) ? DefaultCustomPanelScopeNote : nota;
        }

        private static List<(string Descripcion, string Nota, bool Acreditado)> BuildTubosEmpleados(Sample? sample, string? notaPanelManual = null)
        {
            var filas = new List<(string, string, bool)>();
            if (sample?.Panels == null) return filas;

            foreach (var sp in sample.Panels.Where(x => !x.IsVoided).OrderBy(x => x.Id))
            {
                // PanelVersion.Panel es el mismo panel por otra via: sirve de respaldo si la
                // consulta no trajo sp.Panel, para no imprimir un guion donde va un nombre.
                var nombrePanel = sp.Panel?.Name ?? sp.PanelVersion?.Panel?.Name ?? sp.CustomText ?? "—";
                // Un tubo anulado (leído por error) no se empleó: fuera del informe.
                foreach (var tubo in sp.Tubes.Where(t => t.IsRead && !t.IsVoided).OrderBy(t => t.TubeNumber))
                {
                    // La nota viene de la definición exacta del tubo (PanelTubeId, v4) o, en
                    // tubos anteriores, del mismo número dentro de la versión fijada en
                    // SamplePanel.PanelVersionId, que es la que se empleó de verdad.
                    var definicion = sp.PanelVersion?.Tubes.FirstOrDefault(pt => pt.Id == tubo.PanelTubeId)
                                     ?? sp.PanelVersion?.Tubes.FirstOrDefault(pt => pt.TubeNumber == tubo.TubeNumber);
                    // Un panel escrito a mano no tiene definición ni acreditación: lo dice en
                    // vez de dejar la nota en blanco, que no distingue "no aplica" de "nadie la
                    // escribió".
                    var nota = sp.PanelVersionId == null
                        ? (notaPanelManual ?? DefaultCustomPanelScopeNote)
                        : definicion?.Notes ?? "";
                    // Un panel escrito a mano nunca esta acreditado, y un tubo cuya definicion
                    // no se puede resolver tampoco se afirma que lo este: ante la duda, no
                    // acreditado. Sobredeclarar es lo que el §11 de CEA-ENAC-01 castiga.
                    var acreditado = sp.PanelVersionId != null && definicion?.IsAccredited == true;
                    filas.Add(($"{nombrePanel} — T{tubo.TubeNumber}: {tubo.MarkerList}", nota.Trim(), acreditado));
                }
            }
            return filas;
        }


    }
}
