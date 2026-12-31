using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Backend.Routes
{
    // Marks endpoints that read the multipart form themselves (so they can turn an oversized
    // body into a 413), so the docs can still show a file picker for them.
    public sealed record MultipartUploadMetadata(
        string FieldName = "file",
        string Description = "The file to upload",
        bool IncludeParentId = true);

    public sealed class MultipartUploadOperationFilter : IOperationFilter
    {
        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            var upload = context.ApiDescription.ActionDescriptor.EndpointMetadata.OfType<MultipartUploadMetadata>().FirstOrDefault();
            if (upload == null)
                return;

            var properties = new Dictionary<string, IOpenApiSchema>
            {
                [upload.FieldName] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary", Description = upload.Description }
            };
            if (upload.IncludeParentId)
                properties["parentId"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Folder ID to upload into (omit for the root)" };

            operation.RequestBody = new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["multipart/form-data"] = new OpenApiMediaType
                    {
                        Schema = new OpenApiSchema
                        {
                            Type = JsonSchemaType.Object,
                            Required = new HashSet<string> { upload.FieldName },
                            Properties = properties
                        }
                    }
                }
            };
        }
    }
}
