using Stock.Services;

using Microsoft.EntityFrameworkCore;
using Stock.Data;

namespace Stock
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Add services to the container.
            builder.Services.AddControllersWithViews();
            builder.Services.AddMemoryCache();
            builder.Services.AddHttpClient(nameof(StockPredictionService))
                .SetHandlerLifetime(TimeSpan.FromMinutes(30))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    CookieContainer = new System.Net.CookieContainer(),
                    UseCookies = true,
                    AutomaticDecompression = System.Net.DecompressionMethods.All
                });
            builder.Services.AddScoped<IStockPredictionService, StockPredictionService>();
            builder.Services.AddScoped<ITftForecastService, TftForecastService>();

            builder.Services.AddDbContext<StockDbContext>(options =>
                options.UseSqlServer(builder.Configuration.GetConnectionString("StockDb")));
            builder.Services.AddScoped<IPredictionHistoryService, PredictionHistoryService>();
            builder.Services.AddScoped<IPredictionAccuracyService, PredictionAccuracyService>();

            var app = builder.Build();

            // Apply any pending EF Core migrations automatically on startup.
            using (var scope = app.Services.CreateScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<StockDbContext>();
                dbContext.Database.Migrate();
            }

            // Configure the HTTP request pipeline.
            if (!app.Environment.IsDevelopment())
            {
                app.UseExceptionHandler("/Home/Error");
                // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
                app.UseHsts();
            }

            app.UseHttpsRedirection();
            app.UseRouting();

            app.UseAuthorization();

            app.MapStaticAssets();
            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}")
                .WithStaticAssets();

            app.Run();
        }
    }
}
