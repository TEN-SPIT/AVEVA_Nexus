using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Services;

namespace AVEVA_Nexus.Controllers
{
    // Panel-only guard routes; every method refuses with 401 unless the request carries the panel session.
    public class GuardController
    {
        private readonly GuardService _service;

        public GuardController() : this(new GuardService()) { }

        public GuardController(IAvevaProvider provider) : this(new GuardService(provider)) { }

        private GuardController(GuardService service)
        {
            _service = service;
        }

        // Lazy start of the guard state (also used by the Monitor routes).
        public void EnsureStarted() { _service.EnsureStarted(); }

        public ApiResponse Set(bool panel, string json) { return Ok(_service.Set(panel, json)); }
        public ApiResponse Mode(bool panel, string json) { return Ok(_service.Mode(panel, json)); }
        public ApiResponse Panic(bool panel) { return Ok(_service.Panic(panel)); }
        public ApiResponse Acknowledge(bool panel) { return Ok(_service.Acknowledge(panel)); }
        public ApiResponse Discard(bool panel, string json) { return Ok(_service.Discard(panel, json)); }

        static ApiResponse Ok(object data) { return new ApiResponse { Success = true, Data = data }; }
    }
}
