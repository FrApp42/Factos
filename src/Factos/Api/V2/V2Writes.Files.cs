using Factos.Api.Authorization;
using Factos.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.V2;

/// Files attached to an expense: one per request, multipart/form-data field `file`. No
/// `Idempotency-Key` (its hash covers JSON bodies): a repeated upload is kept twice.
public partial class V2WriteController
{
    private const long MaxUpload = ExpenseFiles.MaxBytes + 64 * 1024;   // the file and its multipart envelope

    private Task<Owner?> ExpenseOwner(int id)
        => db.Expenses.Where(e => e.Id == id && e.CompanyId == Company).Select(e => new Owner(e.CreatorId)).SingleOrDefaultAsync();

    [HttpPost("expenses/{id:int}/files")]
    [NoFormBinding]
    [RequestSizeLimit(MaxUpload)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxUpload)]
    public async Task<IActionResult> AttachExpenseFile(int id, [FromServices] ExpenseFiles files)
    {
        Owner? owner = await ExpenseOwner(id);
        return await Write("edit-expense", new BouncerModel("expense", id, owner?.CreatorId), creating: false, async _ =>
        {
            if (Request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true)
                return (LaravelResponse.Message(StatusCodes.Status415UnsupportedMediaType, "The body must be multipart/form-data."), id);
            IFormFile? file;
            try { file = (await Request.ReadFormAsync()).Files.GetFile("file"); }
            catch (InvalidDataException) { return (InvalidFile("The body must be valid multipart/form-data of at most 10 MB."), id); }
            catch (BadHttpRequestException e) { return (LaravelResponse.Message(e.StatusCode, "The file must not be greater than 10 MB."), id); }
            if (file is null || file.Length == 0)
                return (InvalidFile("The file field is required."), id);
            if (file.FileName.Length > 200)
                return (InvalidFile("The file name must not be greater than 200 characters."), id);

            using MemoryStream content = new();
            await file.CopyToAsync(content);
            await files.SaveAsync(id, file.FileName, content.ToArray());
            return (Created(new Dictionary<string, object?> { ["data"] = V2Controller.FileRows(files, id) }), id);
        }, exists: owner is not null, body: false, transaction: false);
    }

    [HttpDelete("expenses/{id:int}/files/{name}")]
    public async Task<IActionResult> DetachExpenseFile(int id, string name, [FromServices] ExpenseFiles files)
    {
        Owner? owner = await ExpenseOwner(id);
        return await Write("edit-expense", new BouncerModel("expense", id, owner?.CreatorId), creating: false, _ =>
        {
            if (files.Find(id, name) is null)
                return Task.FromResult<(IActionResult, long?)>((LaravelResponse.Message(StatusCodes.Status404NotFound, "Not found."), id));
            files.Remove(id, name);
            return Task.FromResult<(IActionResult, long?)>((Success(), id));
        }, exists: owner is not null, body: false, transaction: false);
    }

    private static IActionResult InvalidFile(string message)
        => LaravelResponse.ValidationError(new Dictionary<string, string[]> { ["file"] = [message] });
}
