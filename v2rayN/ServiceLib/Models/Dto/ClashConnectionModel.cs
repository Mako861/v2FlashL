namespace ServiceLib.Models.Dto;

public class ClashConnectionModel
{
    public string? Id { get; set; }
    public string? Network { get; set; }
    public string? Type { get; set; }
    public string? Host { get; set; }
    public ulong Upload { get; set; }
    public ulong Download { get; set; }
    public string? UploadTraffic { get; set; }
    public string? DownloadTraffic { get; set; }
    public string? UploadSpeed { get; set; }
    public string? DownloadSpeed { get; set; }
    public double Time { get; set; }
    public string? Elapsed { get; set; }
    public string? ElapsedText { get; set; }
    public string? Rule { get; set; }
    public string? RuleHint { get; set; }
    public string? Chains { get; set; }
    public string? Process { get; set; }
    public string? ProcessPath { get; set; }
    public string? ProcessDetail { get; set; }
    public string? Source { get; set; }
    public string? Destination { get; set; }
    public string? DestinationPort { get; set; }
}
