using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Services;

namespace AVEVA_Nexus.Controllers
{
    public class WorkController
    {
        private readonly WorkService _service;

        public WorkController() : this(new WorkService()) { }

        public WorkController(IAvevaProvider provider) : this(new WorkService(provider)) { }

        private WorkController(WorkService service)
        {
            _service = service;
        }

        public ApiResponse Save(string json)
        {
            return new ApiResponse { Success = true, Data = _service.Save(json) };
        }
    }
}
