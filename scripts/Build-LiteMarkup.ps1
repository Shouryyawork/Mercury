[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InputFile,
    [Parameter(Mandatory)][string]$OutputFile
)

$ErrorActionPreference = 'Stop'
$document = [xml]::new()
$document.PreserveWhitespace = $true
$document.Load((Resolve-Path -LiteralPath $InputFile).Path)
$namespaces = [Xml.XmlNamespaceManager]::new($document.NameTable)
$namespaces.AddNamespace('x', 'http://schemas.microsoft.com/winfx/2006/xaml')
foreach ($element in @($document.SelectNodes('//*[@x:Uid="MercuryFullOnly"]', $namespaces))) {
    $null = $element.ParentNode.RemoveChild($element)
}
foreach ($element in @($document.SelectNodes('//*[local-name()="ConceptTextBox"]'))) {
    $basicEditor = $document.CreateElement('TextBox', $document.DocumentElement.NamespaceURI)
    foreach ($attribute in $element.Attributes) {
        $null = $basicEditor.Attributes.Append($attribute.CloneNode($true))
    }
    while ($element.HasChildNodes) { $null = $basicEditor.AppendChild($element.FirstChild) }
    $null = $element.ParentNode.ReplaceChild($basicEditor, $element)
}
$destination = [IO.Path]::GetFullPath($OutputFile)
$null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
# Keep generated markup unchanged on incremental builds.
$content = $document.OuterXml
if (![IO.File]::Exists($destination) -or [IO.File]::ReadAllText($destination) -cne $content) {
    [IO.File]::WriteAllText($destination, $content)
}
