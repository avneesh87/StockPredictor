using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Stock.Models;
using Stock.Services;

namespace Stock.Controllers
{
    public class HomeController : Controller
    {
        private readonly ILogger<HomeController> _logger;
        private readonly IStockPredictionService _stockPredictionService;
        private readonly IPredictionHistoryService _predictionHistoryService;
        private readonly IPredictionAccuracyService _predictionAccuracyService;

        public HomeController(
            ILogger<HomeController> logger,
            IStockPredictionService stockPredictionService,
            IPredictionHistoryService predictionHistoryService,
            IPredictionAccuracyService predictionAccuracyService)
        {
            _logger = logger;
            _stockPredictionService = stockPredictionService;
            _predictionHistoryService = predictionHistoryService;
            _predictionAccuracyService = predictionAccuracyService;
        }

        public async Task<IActionResult> Index()
        {
            ViewBag.SavedSymbols = await _predictionHistoryService.GetSavedSymbolsAsync();
            return View(new StockPredictionViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Index(StockPredictionViewModel input)
        {
            ViewBag.SavedSymbols = await _predictionHistoryService.GetSavedSymbolsAsync();

            if (string.IsNullOrWhiteSpace(input.CompanySymbol))
            {
                ModelState.AddModelError(nameof(input.CompanySymbol), "Company name/symbol is required.");
                return View(input);
            }

            var result = await _stockPredictionService.PredictAsync(input.CompanySymbol, input.DataSource);

            await _predictionHistoryService.SaveAsync(result);

            return View(result);
        }

        public async Task<IActionResult> History(string? symbol)
        {
            var history = await _predictionHistoryService.GetRecentAsync(symbol);
            return View(history);
        }

        public async Task<IActionResult> Accuracy(string? symbol)
        {
            var accuracy = await _predictionAccuracyService.GetAccuracyAsync(symbol);
            return View(accuracy);
        }

        public IActionResult Privacy()
        {
            return View();
        }

        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }
    }
}
