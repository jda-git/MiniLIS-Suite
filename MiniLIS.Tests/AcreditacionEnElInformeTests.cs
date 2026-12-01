using FluentAssertions;
using MiniLIS.Domain.Entities;
using MiniLIS.Infrastructure.Services;
using MiniLIS.Tests.TestSupport;
using System.Threading.Tasks;
using Xunit;

namespace MiniLIS.Tests
{
    /// <summary>
    /// Que la declaración de acreditación llega de verdad al documento emitido (v4.12).
    ///
    /// <para>Se comprueba sobre el ODT y no sobre el PDF porque su contenido es XML legible y
    /// se puede afirmar qué texto sale y cuál no; el PDF comprime. Lo que se verifica aquí es
    /// el cableado —que el documento usa la declaración—, no las reglas, que están en
    /// <see cref="AcreditacionTests"/>.</para>
    /// </summary>
    public class AcreditacionEnElInformeTests
    {
        private const string Numero = "1234/LE5678";
        private const string Titular = "Servicio de Hematología del Hospital X";

        /// <summary>Un estudio con dos tubos leídos, cada uno de su panel, para poder hacer
        /// que uno esté acreditado y el otro no.</summary>
        private static async Task<SampleReport> SeedAsync(TestDb db, bool tubo1Acreditado, bool tubo2Acreditado)
        {
            using var ctx = db.CreateContext();
            var patient = EntityBuilders.NewPatient(nhc: "NHC-ENAC");
            var request = EntityBuilders.NewRequest(patient, requestNumber: "REQ-ENAC");
            var sample = EntityBuilders.NewSample(request, sampleNumber: "26-7001");

            var p1 = new Panel { Code = "P-UNO", Name = "Panel uno" };
            var p2 = new Panel { Code = "P-DOS", Name = "Panel dos" };
            ctx.Panels.AddRange(p1, p2);
            await ctx.SaveChangesAsync();

            var v1 = new PanelVersion { PanelId = p1.Id, Ordinal = 1, VersionMajor = 1 };
            var v2 = new PanelVersion { PanelId = p2.Id, Ordinal = 1, VersionMajor = 1 };
            ctx.PanelVersions.AddRange(v1, v2);
            await ctx.SaveChangesAsync();

            v1.Tubes.Add(new PanelTube { PanelVersion = v1, TubeNumber = 1, MarkerList = "CD45/CD34", IsAccredited = tubo1Acreditado });
            v2.Tubes.Add(new PanelTube { PanelVersion = v2, TubeNumber = 1, MarkerList = "CD19/CD3", IsAccredited = tubo2Acreditado });
            await ctx.SaveChangesAsync();

            var sp1 = new SamplePanel { Sample = sample, PanelId = p1.Id, PanelVersionId = v1.Id, IsRequested = true };
            sp1.Tubes.Add(new SampleTube { SamplePanel = sp1, TubeNumber = 1, MarkerList = "CD45/CD34", IsRead = true });
            var sp2 = new SamplePanel { Sample = sample, PanelId = p2.Id, PanelVersionId = v2.Id, IsRequested = true };
            sp2.Tubes.Add(new SampleTube { SamplePanel = sp2, TubeNumber = 1, MarkerList = "CD19/CD3", IsRead = true });
            sample.Panels.Add(sp1);
            sample.Panels.Add(sp2);
            ctx.Samples.Add(sample);
            await ctx.SaveChangesAsync();

            var report = new SampleReport
            {
                SampleId = sample.Id,
                Sample = sample,
                ReportBody = "Cuerpo del informe",
                Conclusions = "Hallazgos compatibles con sindrome linfoproliferativo.",
                CreatedBy = 1
            };
            ctx.SampleReports.Add(report);
            await ctx.SaveChangesAsync();
            return report;
        }

        private static async Task ConfigurarEnacAsync(TestDb db, bool suspendida = false)
        {
            using var ctx = db.CreateContext();
            var master = new MasterDataService(ctx);
            await master.SaveSettingAsync(DocumentService.EnacNumberKey, Numero, "");
            await master.SaveSettingAsync(DocumentService.EnacHolderKey, Titular, "");
            if (suspendida) await master.SaveSettingAsync(DocumentService.EnacSuspendedKey, "true", "");
        }

        private static async Task<string> OdtAsync(TestDb db, SampleReport report)
        {
            using var ctx = db.CreateContext();
            var service = new DocumentService(ctx, new MasterDataService(ctx), new LocalTimeService(),
                                              new PatientService(ctx, new FakeCurrentUserService()));
            return LeerContentXml(await service.GenerateOdtAsync(report));
        }

        private static string LeerContentXml(byte[] odt)
        {
            using var ms = new System.IO.MemoryStream(odt);
            using var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
            using var entry = zip.GetEntry("content.xml")!.Open();
            using var reader = new System.IO.StreamReader(entry, System.Text.Encoding.UTF8);
            // Se descodifican las entidades: EncodeForOdt escribe los acentos como &#243; y
            // compararlos así haría ilegibles las aserciones —y dependientes de la forma de
            // escapar, que no es lo que se está probando—.
            return System.Net.WebUtility.HtmlDecode(reader.ReadToEnd());
        }

        [Fact]
        public async Task Sin_configurar_el_expediente_el_informe_sale_como_antes()
        {
            // Hoy el laboratorio todavía no tiene número de expediente. Hasta que lo tenga, el
            // informe no debe cambiar ni mencionar a ENAC.
            using var db = new TestDb();
            var report = await SeedAsync(db, true, true);

            var odt = await OdtAsync(db, report);

            odt.Should().NotContain("acreditado por ENAC");
            odt.Should().NotContain("Informe emitido por:");
        }

        [Fact]
        public async Task Con_todo_acreditado_el_informe_lleva_la_referencia_y_nada_marcado()
        {
            using var db = new TestDb();
            var report = await SeedAsync(db, true, true);
            await ConfigurarEnacAsync(db);

            var odt = await OdtAsync(db, report);

            odt.Should().Contain("Laboratorio acreditado por ENAC con acreditación Nº 1234/LE5678 " +
                                 "de acuerdo a la norma UNE-EN ISO 15189");
            odt.Should().Contain($"Informe emitido por: {Titular}", "el titular es obligatorio");
            odt.Should().NotContain(Acreditacion.LeyendaNoAmparadas,
                "sin nada fuera del alcance no hay nada que matizar");
        }

        [Fact]
        public async Task Con_mezcla_se_marca_el_tubo_no_acreditado_la_conclusion_y_aparece_la_leyenda()
        {
            using var db = new TestDb();
            var report = await SeedAsync(db, tubo1Acreditado: true, tubo2Acreditado: false);
            await ConfigurarEnacAsync(db);

            var odt = await OdtAsync(db, report);

            odt.Should().Contain("Laboratorio acreditado por ENAC", "sigue habiendo actividad acreditada");
            odt.Should().Contain("Panel dos — T1: CD19/CD3 *", "el tubo fuera del alcance va marcado");
            odt.Should().NotContain("Panel uno — T1: CD45/CD34 *", "el acreditado no se marca");
            odt.Should().Contain("sindrome linfoproliferativo. *",
                "con mezcla, la interpretación tampoco está amparada");
            odt.Should().Contain(Acreditacion.LeyendaNoAmparadas);
        }

        [Fact]
        public async Task Sin_ningun_tubo_acreditado_no_aparece_la_marca()
        {
            // Aunque el expediente esté configurado: no cabe marca en un informe sin ninguna
            // actividad acreditada.
            using var db = new TestDb();
            var report = await SeedAsync(db, false, false);
            await ConfigurarEnacAsync(db);

            var odt = await OdtAsync(db, report);

            odt.Should().NotContain("Laboratorio acreditado por ENAC");
            odt.Should().NotContain("Informe emitido por:");
            odt.Should().NotContain("CD19/CD3 *", "sin marca no se marca nada: no hay nada que distinguir");
            odt.Should().NotContain("linfoproliferativo. *");
        }

        [Fact]
        public async Task Con_la_acreditacion_suspendida_se_retira_la_marca_y_se_advierte()
        {
            using var db = new TestDb();
            var report = await SeedAsync(db, true, true);
            await ConfigurarEnacAsync(db, suspendida: true);

            var odt = await OdtAsync(db, report);

            odt.Should().NotContain("Laboratorio acreditado por ENAC");
            odt.Should().Contain("no está cubierto por la acreditación de ENAC");
        }

        [Fact]
        public async Task La_leyenda_sale_en_el_cuerpo_del_documento_y_no_en_letra_pequena()
        {
            // Mismo tamaño que el cuerpo. El resto del pie usa SmallValue (8pt) y GreySmall;
            // la acreditación tiene estilo propio a 10pt justamente por esta exigencia.
            using var db = new TestDb();
            var report = await SeedAsync(db, true, false);
            await ConfigurarEnacAsync(db);

            var odt = await OdtAsync(db, report);

            odt.Should().Contain("EnacText");
            odt.Should().NotContain("SmallValue\">" + Acreditacion.LeyendaNoAmparadas);
        }

        [Fact]
        public async Task El_PDF_se_genera_con_la_acreditacion_puesta()
        {
            // El ODT cubre el contenido; aquí solo que el PDF no revienta con el bloque nuevo
            // en el pie y que ocupa más que sin él.
            using var db = new TestDb();
            var report = await SeedAsync(db, true, false);

            using (var ctx = db.CreateContext())
            {
                var service = new DocumentService(ctx, new MasterDataService(ctx), new LocalTimeService(),
                                                  new PatientService(ctx, new FakeCurrentUserService()));
                var sinEnac = await service.GeneratePdfAsync(report);

                await ConfigurarEnacAsync(db);

                using var ctx2 = db.CreateContext();
                var service2 = new DocumentService(ctx2, new MasterDataService(ctx2), new LocalTimeService(),
                                                   new PatientService(ctx2, new FakeCurrentUserService()));
                var conEnac = await service2.GeneratePdfAsync(report);

                conEnac.Length.Should().BeGreaterThan(sinEnac.Length,
                    "la referencia, la leyenda y los asteriscos añaden contenido");
            }
        }
    }
}
