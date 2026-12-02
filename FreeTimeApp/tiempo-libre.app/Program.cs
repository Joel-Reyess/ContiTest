using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using Microsoft.EntityFrameworkCore;
using tiempo_libre.Models;
using Swashbuckle.AspNetCore.SwaggerUI;
using Swashbuckle.AspNetCore.Swagger;
using Microsoft.IdentityModel.Logging;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// Configuración global de Serilog
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .CreateLogger();
builder.Host.UseSerilog();

// Add services to the container.
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
        options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddDbContext<FreeTimeDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));
// builder.Services.AddScoped<IRepository<WeatherForecast>, WeatherForecastRepository>();

// Register services
builder.Services.AddScoped<tiempo_libre.Services.GeneraReservacionTurnosService>();
builder.Services.AddScoped<tiempo_libre.Services.CalendariosEmpleadosService>();
builder.Services.AddScoped<tiempo_libre.Services.CalendarioGrupoService>();
builder.Services.AddScoped<tiempo_libre.Services.RolSemanalCalculoService>();
builder.Services.AddScoped<tiempo_libre.Services.VacacionesService>();
builder.Services.AddScoped<tiempo_libre.Services.AusenciaService>();
builder.Services.AddScoped<tiempo_libre.Services.ConfiguracionVacacionesService>();
builder.Services.AddScoped<tiempo_libre.Services.AsignacionAutomaticaService>();
builder.Services.AddScoped<tiempo_libre.Services.NotificacionesService>();
builder.Services.AddScoped<tiempo_libre.Services.ReservaVacacionesService>();
builder.Services.AddScoped<tiempo_libre.Services.BloquesReservacionService>();
builder.Services.AddScoped<tiempo_libre.Services.EstadosBloquesService>();
builder.Services.AddScoped<tiempo_libre.Services.ValidadorPorcentajeService>();
builder.Services.AddScoped<tiempo_libre.Services.DashboardProgramacionAnualService>();
builder.Services.AddScoped<tiempo_libre.Services.ReprogramacionService>();
builder.Services.AddScoped<tiempo_libre.Services.FestivoTrabajadoService>();
builder.Services.AddScoped<tiempo_libre.Services.VacacionLaboradaService>();
builder.Services.AddScoped<tiempo_libre.Services.ReprogramacionPostIncapacidadService>();
builder.Services.AddScoped<tiempo_libre.Services.ReprogramacionDiaEmpresaService>();
builder.Services.AddScoped<tiempo_libre.Services.DiasEmpresaEnDescansoService>();
builder.Services.AddScoped<tiempo_libre.Services.VacacionesRetenidasService>();
builder.Services.AddScoped<tiempo_libre.Services.PorcentajesSolicitudesService>();
builder.Services.AddScoped<tiempo_libre.Services.LimitePorcentajeService>();
builder.Services.AddScoped<tiempo_libre.Services.CapacidadPorcentajeService>();
builder.Services.AddScoped<tiempo_libre.Services.ReglasDomingoService>();
builder.Services.AddScoped<tiempo_libre.Services.MovimientoMasivoDiasEmpresaService>();
builder.Services.AddScoped<tiempo_libre.Services.VacacionesExportService>();
builder.Services.AddScoped<tiempo_libre.Services.ReportesVacacionesService>();
builder.Services.AddScoped<tiempo_libre.Services.PermutaService>();
builder.Services.AddScoped<tiempo_libre.Services.PermisosIncapacidadesService>();
builder.Services.AddScoped<tiempo_libre.Services.FechasInvertidasSapService>();
builder.Services.AddScoped<tiempo_libre.Services.ISuplenciaService, tiempo_libre.Services.SuplenciaService>();
builder.Services.AddScoped<tiempo_libre.Services.SolicitudesPermisosService>();
builder.Services.AddScoped<tiempo_libre.Services.SincronizacionRolesService>();
builder.Services.AddScoped<tiempo_libre.Services.EdicionDiasEmpresaService>();
builder.Services.AddScoped<tiempo_libre.Services.ReglasTurnoService>();
builder.Services.AddScoped<tiempo_libre.Services.RotacionesProgramadasService>();
// Email Service con configuración SMTP
builder.Services.AddSingleton<tiempo_libre.Services.IEmailService, tiempo_libre.Services.EmailService>();

// Servicio de recuperación de contraseña
builder.Services.AddScoped<tiempo_libre.Services.IRecuperacionPasswordService, tiempo_libre.Services.RecuperacionPasswordService>();

// Servicios en segundo plano. Se pueden apagar por configuración
// ("BackgroundServices:Habilitados": false) para el entorno de pruebas: ahí no
// interesa que corran las sincronizaciones de SAP ni las rotaciones agendadas,
// y dejarlas prendidas hace que dos instancias escriban en paralelo y que la
// máquina cargue dos veces el mismo trabajo.
var backgroundServicesHabilitados =
    builder.Configuration.GetValue("BackgroundServices:Habilitados", true);

if (backgroundServicesHabilitados)
{
    // Background service para actualizar estados automáticamente
    builder.Services.AddHostedService<tiempo_libre.Services.ActualizacionEstadosBackgroundService>();

    //Background para actualizar roles automaticamente
    builder.Services.AddHostedService<tiempo_libre.Services.SincronizacionRolesBackgroundService>();
    // Background service para sincronizar permisos desde tabla de staging
    builder.Services.AddHostedService<tiempo_libre.Services.SincronizacionPermisosBackgroundService>();

    // Background service para ejecutar rotaciones de reglas agendadas a fecha futura
    builder.Services.AddHostedService<tiempo_libre.Services.EjecucionRotacionesProgramadasBackgroundService>();
}

// Configuración CORS para permitir peticiones desde el frontend
var allowedOrigins = new[] {
    "http://localhost:5173",
    "http://localhost:5174",
    "http://localhost:5175",
    "http://slas052a:5173",
    "https://x5xc1dsr-5173.usw3.devtunnels.ms",
    "https://848g8g8w-5173.usw3.devtunnels.ms" 
    // Agrega aquí otros orígenes permitidos
};
builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
        policy.SetIsOriginAllowed(origin =>
        {
            if (string.IsNullOrEmpty(origin)) return false;
            
            // Permitir localhost en cualquier puerto
            if (origin.StartsWith("http://localhost") || 
                origin.StartsWith("http://slas052a")) return true;
            
            // Permitir cualquier subdominio de devtunnels.ms
            if (origin.Contains(".devtunnels.ms")) return true;
            
            return false;
        })
        .AllowAnyHeader()
        .AllowAnyMethod()
        .AllowCredentials()
    );
});

// JWT Authentication
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = false;
    options.SaveToken = true;
    options.UseSecurityTokenValidators = true;
    options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
    {
        ValidateIssuer = false,
        ValidateAudience = false,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = false,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("jCCAeagAwIBAgIJAJjMBdn72zEjMA0GCSqGSIb3DQEBCwUAMC0CwyW6DQjJSGCqHwe"))
        /*{ 
            KeyId = "FreeTimeApp" // Aquí puedes agregar un "kid" si es necesario
        },*/
    };
});

builder.Services.AddAuthorization();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// app.UseHttpsRedirection();
// Se comenta esta línea. Causa el error "Failed to determine the https port for redirect" 
// porque el contenedor está configurado para escuchar solo en HTTP. 
// En un entorno de producción real, un reverse proxy (como Nginx o un Load Balancer) se encargaría del HTTPS.


// Habilita CORS antes de autenticación/autorización
app.UseCors("FrontendPolicy");

// Middleware para rechazar tokens de sesión cerrada
app.UseMiddleware<tiempo_libre.Middlewares.LogoutTokenMiddleware>();

// Middleware de autorización por roles personalizado
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<tiempo_libre.Middlewares.RoleAuthorizationMiddleware>();

app.MapControllers();

// Cargar reglas de turno desde BD al startup (fallback: diccionario hardcoded en TurnosHelper)
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<tiempo_libre.Models.FreeTimeDbContext>();
    tiempo_libre.Helpers.TurnosHelper.Reload(db);
}

// Database initialization removed - using .bak restore instead of migrations and seeders

IdentityModelEventSource.ShowPII = true;
IdentityModelEventSource.LogCompleteSecurityArtifact = true;

app.Run();
