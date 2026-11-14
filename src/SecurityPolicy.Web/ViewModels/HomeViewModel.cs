namespace SecurityPolicy.Web.ViewModels;

public sealed record HomeViewModel(string EnvironmentName, bool ApiAvailable, bool DatabaseReady);
