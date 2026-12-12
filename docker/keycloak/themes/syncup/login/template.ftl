<#macro registrationLayout bodyClass="" displayInfo=false displayMessage=true>
<!DOCTYPE html>
<html lang="en" class="syncup-keycloak">
<head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <meta name="robots" content="noindex, nofollow">
    <title>SyncUp Rocks LIVE! - <#nested "title"></title>
    <#if properties.styles??>
        <#list properties.styles?split(' ') as style>
            <link href="${url.resourcesPath}/${style}" rel="stylesheet"/>
        </#list>
    </#if>
</head>
<body class="${bodyClass!}">
<main class="syncup-shell">
    <section class="syncup-card" aria-label="SyncUp Rocks authentication">
        <header class="syncup-brand">
            <p class="syncup-eyebrow">SYNCUP ROCKS</p>
            <h1>SyncUp <span>Rocks</span> <em>LIVE!</em></h1>
        </header>

        <#if displayMessage && message?has_content && (message.type != 'warning' || !isAppInitiatedAction??)>
            <div class="syncup-message syncup-message-${message.type}" role="${message.type == 'error'?then('alert','status')}">
                ${kcSanitize(message.summary)?no_esc}
            </div>
        </#if>

        <#nested "form">

        <#if displayInfo>
            <div class="syncup-info"><#nested "info"></div>
        </#if>

        <div class="syncup-home">
            <a href="${properties.homeUrl!'/'}">${msg("backToApplication")}</a>
        </div>
    </section>
</main>
</body>
</html>
</#macro>
