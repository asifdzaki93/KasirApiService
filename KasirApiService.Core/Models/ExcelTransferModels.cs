namespace KasirApiService.Core.Models;

public sealed record ExcelImportRowIssue(
    int RowNumber,
    string? Code,
    string Severity,
    string Message);

public sealed record ExcelSheetImportSummary(
    string SheetName,
    int TotalRows,
    int Inserted,
    int Updated,
    int Skipped,
    int Errors,
    List<ExcelImportRowIssue> Issues);

public sealed record ExcelImportResultDto(
    bool DryRun,
    string FileName,
    string Format,
    bool UpdateExisting,
    bool UpdateStock,
    int TotalRows,
    int TotalInserted,
    int TotalUpdated,
    int TotalSkipped,
    int TotalErrors,
    List<ExcelSheetImportSummary> Sheets);

public sealed record ExcelSheetSchemaInfo(
    string Name,
    string TableName,
    int DependencyOrder,
    IReadOnlyList<string> Columns);

public sealed record ExcelExportMetadataDto(
    IReadOnlyList<string> SupportedFormats,
    IReadOnlyList<ExcelSheetSchemaInfo> Sheets);

