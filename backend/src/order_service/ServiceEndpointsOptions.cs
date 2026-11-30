namespace OrderService;

public sealed class ServiceEndpointsOptions
{
    public const string SectionName = "ServiceEndpoints";

    public string InventoryServiceUrl { get; set; } = "http://localhost:5102";
    public string PaymentServiceUrl { get; set; } = "http://localhost:5103";
}