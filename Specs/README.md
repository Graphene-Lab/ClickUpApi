# Local OpenAPI inputs

`generate-clients.ps1` downloads ClickUp's public OpenAPI descriptions into this
directory and creates normalized Kiota inputs beside them. The JSON files remain
local and are excluded from Git; generated C# sources are committed under
`Client/`.
