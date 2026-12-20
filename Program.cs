using Dapper;
using Npgsql;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

QuestPDF.Settings.License = LicenseType.Community;
DefaultTypeMap.MatchNamesWithUnderscores = true;
SqlMapper.AddTypeHandler(new DateOnlyHandler());
SqlMapper.AddTypeHandler(new NullableDateOnlyHandler());

var builder = WebApplication.CreateBuilder(args);
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrEmpty(port)) builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var raw = Environment.GetEnvironmentVariable("DATABASE_URL")
          ?? builder.Configuration.GetConnectionString("Default")
          ?? throw new InvalidOperationException("Falta la cadena de conexión.");
var connStr = NormalizeConn(raw);

builder.Services.AddSingleton(NpgsqlDataSource.Create(connStr));
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();
app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", async (NpgsqlDataSource db) =>
{
    await using var c = await db.OpenConnectionAsync();
    await c.ExecuteScalarAsync("select 1");
    return Results.Ok(new { status = "ok" });
});

app.MapGet("/api/clients", async (NpgsqlDataSource db) =>
{
    await using var c = await db.OpenConnectionAsync();
    return Results.Ok(await c.QueryAsync("select id, name, phone, place, created_at from clients order by name"));
});

app.MapPost("/api/clients", async (ClientIn m, NpgsqlDataSource db) =>
{
    if (string.IsNullOrWhiteSpace(m.Name)) return Results.BadRequest(new { error = "El nombre es obligatorio." });
    await using var c = await db.OpenConnectionAsync();
    var row = await c.QuerySingleAsync(
        "insert into clients (id, name, phone, place, created_at) values (gen_random_uuid(), @Name, @Phone, @Place, now()) returning id, name, phone, place, created_at", m);
    return Results.Created($"/api/clients/{row.id}", row);
});

const string SelectServices = @"select s.id, s.client_id, s.service_date, s.type, s.chem, s.next_date, s.pay, s.amount, s.notes, s.created_at,
  c.name as client_name, c.phone as client_phone, c.place as client_place
  from services s join clients c on c.id = s.client_id";

app.MapGet("/api/services", async (NpgsqlDataSource db) =>
{
    await using var c = await db.OpenConnectionAsync();
    return Results.Ok(await c.QueryAsync(SelectServices + " order by s.service_date desc, s.created_at desc"));
});

app.MapPost("/api/services", async (ServiceIn m, NpgsqlDataSource db) =>
{
    if (m.ClientId == Guid.Empty || string.IsNullOrWhiteSpace(m.Type)) return Results.BadRequest(new { error = "Cliente y tipo son obligatorios." });
    await using var c = await db.OpenConnectionAsync();
    var id = await c.ExecuteScalarAsync<Guid>(
        @"insert into services (id, client_id, service_date, type, chem, next_date, pay, amount, notes, created_at)
          values (gen_random_uuid(), @ClientId, @ServiceDate, @Type, @Chem, @NextDate, @Pay, @Amount, @Notes, now()) returning id", m);
    return Results.Created($"/api/services/{id}", new { id });
});

app.MapPut("/api/services/{id:guid}", async (Guid id, ServiceIn m, NpgsqlDataSource db) =>
{
    await using var c = await db.OpenConnectionAsync();
    var n = await c.ExecuteAsync(
        @"update services set client_id=@ClientId, service_date=@ServiceDate, type=@Type, chem=@Chem, next_date=@NextDate,
          pay=@Pay, amount=@Amount, notes=@Notes where id=@id", new
        { id, m.ClientId, m.ServiceDate, m.Type, m.Chem, m.NextDate, m.Pay, m.Amount, m.Notes });
    return n == 0 ? Results.NotFound() : Results.Ok(new { id });
});

app.MapDelete("/api/services/{id:guid}", async (Guid id, NpgsqlDataSource db) =>
{
    await using var c = await db.OpenConnectionAsync();
    var n = await c.ExecuteAsync("delete from services where id=@id", new { id });
    return n == 0 ? Results.NotFound() : Results.NoContent();
});

app.MapGet("/api/services/{id:guid}/pdf", async (Guid id, NpgsqlDataSource db) =>
{
    await using var c = await db.OpenConnectionAsync();
    var s = await c.QuerySingleOrDefaultAsync<ServiceRow>(SelectServices + " where s.id=@id", new { id });
    if (s is null) return Results.NotFound();
    var pdf = BuildPdf(s);
    return Results.File(pdf, "application/pdf", $"constancia-fumigen-{s.Id.ToString()[..8]}.pdf");
});

app.Run();

static string NormalizeConn(string s)
{
    if (!s.StartsWith("postgres://") && !s.StartsWith("postgresql://")) return s;
    var u = new Uri(s);
    var ui = u.UserInfo.Split(':', 2);
    var b = new NpgsqlConnectionStringBuilder
    {
        Host = u.Host,
        Port = u.Port > 0 ? u.Port : 5432,
        Username = Uri.UnescapeDataString(ui[0]),
        Password = ui.Length > 1 ? Uri.UnescapeDataString(ui[1]) : "",
        Database = u.AbsolutePath.Trim('/'),
        SslMode = SslMode.Require
    };
    return b.ConnectionString;
}

static string Recs(string type)
{
    var t = (type ?? "").ToLowerInvariant();
    if (t.Contains("desratiz")) return "Mantenga cerrados los accesos y selle grietas. No retire los cebos ni los toque. Guarde alimentos en envases herméticos y mantenga a niños y mascotas alejados de los puntos de control. Retire los roedores muertos con guantes y bolsa cerrada.";
    if (t.Contains("reservorio") || t.Contains("cisterna") || t.Contains("tanque")) return "No consuma agua hasta cumplir el tiempo de reposo indicado y deje correr el agua unos minutos antes de usarla. Mantenga las tapas selladas y limpie el tanque cada 6 meses.";
    if (t.Contains("desinfec")) return "Ventile los ambientes antes de reingresar y respete el tiempo de espera indicado. Evite el contacto con superficies tratadas hasta que sequen. Mantenga alejados a niños y mascotas.";
    return "Ventile los ambientes antes de reingresar y respete el tiempo indicado por el técnico. Cubra alimentos y utensilios. No limpie zócalos ni rincones por 7 días. Mantenga alejados a niños y mascotas durante la aplicación.";
}

static byte[] BuildPdf(ServiceRow s)
{
    const string Green = "#059669", Dark = "#0F172A";
    var es = new System.Globalization.CultureInfo("es-PE");
    string D(DateOnly? d) => d.HasValue ? d.Value.ToString("dd 'de' MMMM 'de' yyyy", es) : "—";
    string Nz(string? x) => string.IsNullOrWhiteSpace(x) ? "—" : x;

    return Document.Create(doc => doc.Page(p =>
    {
        p.Size(PageSizes.A4);
        p.Margin(40);
        p.DefaultTextStyle(x => x.FontSize(11).FontColor(Dark));

        p.Header().Column(h =>
        {
            h.Item().Background(Green).Padding(14).Row(r =>
            {
                r.RelativeItem().Column(c =>
                {
                    c.Item().Text("FUMIGEN").FontSize(24).Bold().FontColor(Colors.White);
                    c.Item().Text("Control de plagas y saneamiento ambiental").FontSize(10).FontColor(Colors.White);
                });
                r.ConstantItem(150).AlignRight().AlignMiddle().Text("CONSTANCIA DE SERVICIO").Bold().FontColor(Colors.White);
            });
            h.Item().PaddingTop(4).Text($"N.º {s.Id.ToString()[..8].ToUpper()}  ·  Santiago de Surco, Lima").FontSize(9).FontColor(Colors.Grey.Darken1);
        });

        p.Content().PaddingVertical(18).Column(col =>
        {
            col.Spacing(14);
            col.Item().Element(e => Section(e, "Datos del cliente", new[] { ("Cliente", Nz(s.ClientName)), ("Teléfono", Nz(s.ClientPhone)), ("Lugar / dirección", Nz(s.ClientPlace)) }));
            col.Item().Element(e => Section(e, "Datos del servicio", new[] {
                ("Tipo de servicio", Nz(s.Type)), ("Producto utilizado", Nz(s.Chem)), ("Fecha del servicio", D(s.ServiceDate)),
                ("Próxima fumigación", D(s.NextDate)), ("Medio de pago", Nz(s.Pay)), ("Monto", $"S/ {s.Amount:N2}") }));
            col.Item().Column(c =>
            {
                c.Item().Text("Observaciones").Bold().FontColor(Green);
                c.Item().PaddingTop(3).Border(1).BorderColor(Colors.Grey.Lighten2).Padding(8).Text(Nz(s.Notes));
            });
            col.Item().Column(c =>
            {
                c.Item().Text("Recomendaciones básicas").Bold().FontColor(Green);
                c.Item().PaddingTop(3).Background(Colors.Grey.Lighten4).Padding(8).Text(Recs(s.Type));
            });
        });

        p.Footer().Column(f =>
        {
            f.Item().LineHorizontal(1).LineColor(Green);
            f.Item().PaddingTop(6).AlignCenter().Text("FUMIGEN · WhatsApp +51 904 602 104 · 8:00 a. m. a 6:00 p. m.").FontSize(9).FontColor(Dark);
        });
    })).GeneratePdf();

    static void Section(IContainer e, string title, (string, string)[] rows) =>
        e.Column(c =>
        {
            c.Item().PaddingBottom(4).Text(title).Bold().FontColor("#059669");
            foreach (var (k, v) in rows)
                c.Item().BorderBottom(1).BorderColor(Colors.Grey.Lighten3).PaddingVertical(4).Row(r =>
                {
                    r.ConstantItem(150).Text(k).FontColor(Colors.Grey.Darken1);
                    r.RelativeItem().Text(v).SemiBold();
                });
        });
}

class ClientIn { public string Name { get; set; } = ""; public string? Phone { get; set; } public string? Place { get; set; } }

class ServiceIn
{
    public Guid ClientId { get; set; }
    public DateOnly ServiceDate { get; set; }
    public string Type { get; set; } = "";
    public string? Chem { get; set; }
    public DateOnly? NextDate { get; set; }
    public string? Pay { get; set; }
    public decimal Amount { get; set; }
    public string? Notes { get; set; }
}

class ServiceRow
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public DateOnly ServiceDate { get; set; }
    public string Type { get; set; } = "";
    public string? Chem { get; set; }
    public DateOnly? NextDate { get; set; }
    public string? Pay { get; set; }
    public decimal Amount { get; set; }
    public string? Notes { get; set; }
    public string? ClientName { get; set; }
    public string? ClientPhone { get; set; }
    public string? ClientPlace { get; set; }
}

class DateOnlyHandler : SqlMapper.TypeHandler<DateOnly>
{
    public override DateOnly Parse(object value) => value is DateTime d ? DateOnly.FromDateTime(d) : (DateOnly)value;
    public override void SetValue(System.Data.IDbDataParameter p, DateOnly v) { p.Value = v.ToDateTime(TimeOnly.MinValue); p.DbType = System.Data.DbType.Date; }
}

class NullableDateOnlyHandler : SqlMapper.TypeHandler<DateOnly?>
{
    public override DateOnly? Parse(object value) => value is null or DBNull ? null : value is DateTime d ? DateOnly.FromDateTime(d) : (DateOnly)value;
    public override void SetValue(System.Data.IDbDataParameter p, DateOnly? v) { p.Value = v.HasValue ? v.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value; p.DbType = System.Data.DbType.Date; }
}
