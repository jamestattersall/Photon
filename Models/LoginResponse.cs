namespace Photon.Models
{
    public class LoginResponse
    {
       public string? Message { get; set; }
       public bool IsAuthenticated { get; set; }
       public UserStarter? UserStarter { get; set; }
       /// <summary>The user holds one of AuthSettings:AdminRoles, so may use the admin page.</summary>
       public bool IsAdmin { get; set; }
       /// <summary>The user holds one of AuthSettings:EditRoles, so may change patient values.</summary>
       public bool CanEdit { get; set; }
    }

    public class InitialResponse
    {
        public string userName { get; set; } = string.Empty;
        public bool requireNetworkLogin { get; set; } 
    }
}
