# CRMAssemblyLoader
An assembly CD tool for Dynamics CRM

# Desciption
This tool updates a plugin inside of a dynamics environment

# Building
Requires the .NET 10 SDK.

`dotnet build CRMAssemblyLoader.sln -c Release`

# Usage
This is a command line tool.

Usage:

`CRMAssemblyLoader <connection string> <assembly>`

Example:

`CRMAssemblyLoader "AuthType=ClientSecret;Url=https://environment.crm.dynamics.com/;ClientId=<app id>;ClientSecret=<secret>" Plugin.dll`

This example will load the Plugin.dll assembly into the environment environment.crm.dynamics.com

The connection string is passed to the Dataverse `ServiceClient`, so `AuthType=Office365` is no longer
supported; use `ClientSecret`, `Certificate` or `OAuth` instead.

The plug-in assembly must already be registered in the environment (matched by assembly name). The tool
replaces its content, registers any new plug-in or workflow activity types, and refreshes existing
workflow activities. It exits with an error if a registered type is missing from the new assembly.

# Contributing
If you find a bug or need additional functionality please submit an issue. If you are feeling
generous or adventurous feel free to fix bugs or add functionlity in your own fork and send us
a pull request.