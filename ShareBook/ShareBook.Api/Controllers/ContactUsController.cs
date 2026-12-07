using AutoMapper;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using ShareBook.Api.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using ShareBook.Api.ViewModels;
using ShareBook.Domain;
using ShareBook.Domain.Common;
using ShareBook.Service;
using System.Threading.Tasks;

namespace ShareBook.Api.Controllers;

[Route("api/[controller]")]
[EnableCors("AllowAllHeaders")]
public class ContactUsController(IContactUsService contactUsService,
                           IMapper mapper) : ControllerBase
{
    private readonly IContactUsService _contactUsService = contactUsService;
    private readonly IMapper _mapper = mapper;

    [HttpPost("SendMessage")]
    [EnableRateLimiting(ApiRateLimitPolicies.ContactUs)]
    public async Task<Result<ContactUs>> SendMessageAsync([FromBody]ContactUsVM contactUsVM)
    {
        var contactUS = _mapper.Map<ContactUs>(contactUsVM);

        return await _contactUsService.SendContactUsAsync(contactUS, contactUsVM.RecaptchaReactive ?? string.Empty);
    }
}