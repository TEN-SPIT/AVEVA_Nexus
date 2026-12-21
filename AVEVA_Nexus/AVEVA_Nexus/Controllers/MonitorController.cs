using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Services;

namespace AVEVA_Nexus.Controllers
{
    public class MonitorController
    {
        private readonly MonitorService _service;

        public MonitorController() : this(new MonitorService()) { }

        public MonitorController(IAvevaProvider provider) : this(new MonitorService(provider)) { }

        private MonitorController(MonitorService service)
        {
            _service = service;
        }

        public ApiResponse State()
        {
            return new ApiResponse { Success = true, Data = _service.State() };
        }
    }
}
