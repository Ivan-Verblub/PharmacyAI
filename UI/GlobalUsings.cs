// Типы отчётов и расчёта берутся из DataAPI, чтобы контракт клиента и сервера совпадал.
global using AbcXyzRequest = DataAPI.Models.AbcXyzRequest;
global using AbcXyzReport = DataAPI.Models.AbcXyzReport;
global using AbcXyzCell = DataAPI.Models.AbcXyzCell;
global using AbcXyzRow = DataAPI.Models.AbcXyzRow;
global using SalesAnomaly = DataAPI.Models.SalesAnomaly;
global using SalesAnomalyList = DataAPI.Models.SalesAnomalyList;
global using SalesAnomalyMarkRequest = DataAPI.Models.SalesAnomalyMarkRequest;
global using SalesSeries = DataAPI.Models.SalesSeries;
global using SalesSeriesPoint = DataAPI.Models.SalesSeriesPoint;
global using AnomalyDecisions = DataAPI.Models.AnomalyDecisions;
global using RecommendationCalculation = DataAPI.Models.RecommendationCalculation;
global using RecommendationCalculationResponse = DataAPI.Models.RecommendationCalculationResponse;
global using CalculationStep = DataAPI.Models.CalculationStep;
global using AnomalySettings = DataAPI.Services.AnomalySettings;
global using AbcXyzSettings = DataAPI.Services.AbcXyzSettings;
