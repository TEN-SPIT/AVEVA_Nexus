using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Services;

namespace AVEVA_Nexus.Controllers
{
    // Sandbox routes: they only touch files in the sandbox folder (like the MCP does today), so no
    // ReadOnlyMode check: they work in read-only mode.
    public class SandboxController
    {
        public class SandboxRequest
        {
            public string Kind { get; set; }
            public string Name { get; set; }
            public string Content { get; set; }
        }

        private readonly SandboxService _service;

        public SandboxController() : this(new SandboxService()) { }

        public SandboxController(SandboxService service) { _service = service; }

        public ApiResponse Save(string json)
        {
            SandboxRequest r = Parse(json);
            return new ApiResponse { Success = true, Data = _service.Save(r.Kind, r.Name, r.Content) };
        }

        public ApiResponse Delete(string json)
        {
            SandboxRequest r = Parse(json);
            return new ApiResponse { Success = true, Data = _service.Delete(r.Kind, r.Name) };
        }

        public ApiResponse List()
        {
            return new ApiResponse { Success = true, Data = _service.List() };
        }

        static SandboxRequest Parse(string json)
        {
            SandboxRequest r = Http.JsonBody.Parse<SandboxRequest>(json);
            if (r == null) throw new NexusException("Request body is required", 400);
            return r;
        }
    }
}
