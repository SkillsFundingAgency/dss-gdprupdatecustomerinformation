using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using NCS.DSS.DataUtility.Interfaces;
using NCS.DSS.DataUtility.Models;

namespace NCS.DSS.DataUtility.Functions
{
    public class RetrieveCustomersToBeDeleted
    {
        private readonly ILogger<RetrieveCustomersToBeDeleted> _logger;
        private readonly ISqlDbService _sqlDbService;
        private readonly IServiceBusService _serviceBusService;

        private static int _numberOfSuccesses;
        private static int _numberOfFailures;
        private static string _financialYear;

        private static readonly int[] TargetYears = { 2025, 2026, 2027, 2028, 2029, 2030, 2031, 2032, 2033 };

        public RetrieveCustomersToBeDeleted(ILogger<RetrieveCustomersToBeDeleted> logger, ISqlDbService sqlDbService, IServiceBusService serviceBusService)
        {
            _logger = logger;
            _sqlDbService = sqlDbService;
            _serviceBusService = serviceBusService;
        }

        // To understand the current cron trigger, visit https://crontab.guru/
        [Function(nameof(RetrieveCustomersToBeDeleted))]
        public async Task Run([TimerTrigger("%GdprTimerSchedule%")] TimerInfo timer)
        {
            _logger.LogInformation($"Function '{nameof(RetrieveCustomersToBeDeleted)}' has been invoked");
            var targetYearValues = Environment.GetEnvironmentVariable("TargetYear")?
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(int.Parse)
                .ToList() ?? new List<int>();

            if (targetYearValues.Count == 0)
            {
                throw new InvalidOperationException("TargetYear environment variable is not set or is not a valid integer.");
            }           
            
                
            if(!targetYearValues.All(year => year >= 2025 && year <= 2033))
            {
                _logger.LogInformation("Invalid target year provided. Valid target years are: {ValidTargetYears}", string.Join(", ", TargetYears));
                return;
            }

            try
            {
                int targetYearIndex = 0;

                List<Guid> customerIds = new List<Guid>();

                int targetYear = 0;

                while (targetYearIndex < targetYearValues.Count)
                {
                    targetYear = targetYearValues[targetYearIndex];

                    _financialYear = GetFinancialYear(targetYear);

                    _logger.LogInformation("Retrieving customer IDs where the last interaction date was within the financial year '{FinancialYear}'", _financialYear);

                    customerIds = await _sqlDbService.RetrieveCustomerIdsAsync(targetYear);
                    
                    if(!customerIds.Any())
                    {
                        _logger.LogInformation("No records found for the financial year '{FinancialYear}'", _financialYear);
                        targetYearIndex++;
                        if (targetYearIndex < targetYearValues.Count)
                        {
                            _logger.LogInformation("Moving to the next target year");
                        }
                        else
                        {
                            _logger.LogInformation("No more target years to process");
                        };
                        continue;
                    }
                   
                    _logger.LogInformation("A total of '{CustomerIds}' customers have been identified for the financial year {FinancialYear} to have ttl assigned", customerIds.Count.ToString(), _financialYear);

                    _logger.LogInformation("Sending each customer ID onto a service bus queue for processing");

                    var options = new ParallelOptions()
                    {
                        MaxDegreeOfParallelism = 5
                    };

                    IEnumerable<Guid> customerIdEnumerable = customerIds;
                    string queueName = Environment.GetEnvironmentVariable("GdprQueueName");


                    int _numberOfSuccesses = 0;
                    int _numberOfFailures = 0;

                    await Parallel.ForEachAsync(customerIdEnumerable, options, async (customerId, _) =>
                    {
                        DeleteCustomerQueueMessage message = new DeleteCustomerQueueMessage
                        {
                            CustomerId = customerId,
                            TargetYear = targetYear
                        };

                        try
                        {
                            await _serviceBusService.SendQueueMessageAsync(message, queueName);
                            Interlocked.Increment(ref _numberOfSuccesses); // used for thread safety - https://jeremybytes.blogspot.com/2024/02/parallelforeachasync-and-exceptions.html
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "ERROR: Failed to send queue message in parallel. Exception: {exception}. Customer ID: {customerId}", ex.Message, customerId);
                            Interlocked.Increment(ref _numberOfFailures);
                        }
                    });

                    _logger.LogInformation("Total number of queue messages SUCCESSFULLY sent: {NumberOfSuccesses}", _numberOfSuccesses);
                    _logger.LogInformation("Total number of queue messages FAILED to be sent: {NumberOfFailures}", _numberOfFailures);

                    targetYearIndex++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "INVOCATION ERROR ({name}): function has failed with exception: {exception}", nameof(RetrieveCustomersToBeDeleted), ex.Message);
                throw;
            }

            _logger.LogInformation($"Function '{nameof(RetrieveCustomersToBeDeleted)}' has finished invocation");
        }

        private string GetFinancialYear(int targetYear)
        {
            if (targetYear > 0)
            {
                return $"{targetYear - 7}/{targetYear - 6}";
            }
            return "";
        }
    }
}
