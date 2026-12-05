"""Complete verified native toolbar translations in the pinned Arabic registry."""

import re
import sys
from pathlib import Path
from xml.sax.saxutils import escape

COMMANDS = {
    ".uno:StartPara": {
        "Label": ("Start", "البداية"),
        "TooltipLabel": ("Align Start", "حاذِ إلى البداية"),
    },
    ".uno:EndPara": {
        "Label": ("End", "النهاية"),
        "TooltipLabel": ("Align End", "حاذِ إلى النهاية"),
    },
    ".uno:SetOutline": {
        "Label": ("Outline Format", "تنسيق المخطط التفصيلي"),
    },
    ".uno:StyleNewByExample": {
        "Label": ("New Style from Selection", "إنشاء طراز من التحديد"),
    },
    ".uno:Line": {
        "TooltipLabel": ("Insert Line (double click for multi-selection)", "إدراج خط (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:BasicShapes.rectangle": {
        "TooltipLabel": ("Rectangle (double click for multi-selection)", "مستطيل (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:BasicShapes.ellipse": {
        "TooltipLabel": ("Ellipse (double click for multi-selection)", "قطع ناقص (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:ArrowsToolbox": {
        "TooltipLabel": ("Lines and Arrows (double click for multi-selection)", "الخطوط والأسهم (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:LineToolbox": {
        "TooltipLabel": ("Curves and Polygons (double click for multi-selection)", "المنحنيات والمضلعات (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:ConnectorToolbox": {
        "Label": ("Connectors", "خطوط التوصيل"),
        "TooltipLabel": ("Connectors (double click for multi-selection)", "خطوط التوصيل (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:BasicShapes": {
        "TooltipLabel": ("Basic Shapes (double click for multi-selection)", "الأشكال الأساسية (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:SymbolShapes": {
        "TooltipLabel": ("Symbol Shapes (double click for multi-selection)", "الأشكال الرمزية (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:ArrowShapes": {
        "TooltipLabel": ("Block Arrows (double click for multi-selection)", "الأسهم العريضة (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:FlowChartShapes": {
        "TooltipLabel": ("Flowchart (double click for multi-selection)", "المخطط الانسيابي (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:CalloutShapes": {
        "TooltipLabel": ("Callout Shapes (double click for multi-selection)", "وسائل الشرح (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:StarShapes": {
        "TooltipLabel": ("Stars and Banners (double click for multi-selection)", "النجوم واللافتات (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
    ".uno:ToggleObjectBezierMode": {
        "Label": ("Toggle Point Edit Mode", "تبديل وضع تحرير النقاط"),
    },
}


DRAW_IMPRESS = {
    ".uno:ZoomMode": {
        "Label": ("Zoom & Pan", "تكبير وتحريك"),
        "TooltipLabel": ("Zoom & Pan (Ctrl to Zoom Out, Shift to Pan)",
                         "تكبير وتحريك (Ctrl للتصغير، Shift للتحريك)"),
    },
    ".uno:Objects3DToolbox": {
        "TooltipLabel": ("3D Objects (double click for multi-selection)",
                         "كائنات ثلاثية الأبعاد (انقر نقرًا مزدوجًا للتحديد المتعدد)"),
    },
}


def localize_component(catalog, component_name, entries):
    component = re.compile(
        r'(<oor:component-data\b[^>]* oor:name="' + re.escape(component_name) + r'" '
        r'oor:package="org.openoffice.Office.UI">)(.*?)(</oor:component-data>)',
        re.DOTALL,
    )
    match = component.search(catalog)
    if not match:
        raise ValueError(f"The pinned Arabic command catalog is missing {component_name}")
    commands = match[2]
    for command, properties in entries.items():
        pattern = re.compile(
            r'(<node oor:name="' + re.escape(command) + r'">)(.*?)(</node>)',
            re.DOTALL,
        )
        node = pattern.search(commands)
        if not node:
            raise ValueError(f"The Arabic catalog is missing {command}")
        body = node[2]
        for name, (english, arabic) in properties.items():
            tag = re.compile(
                r'(<prop oor:name="' + name
                + r'" oor:type="xs:string"><value xml:lang="ar">)([^<]*)(</value></prop>)'
            )
            value = tag.search(body)
            if not value:
                raise ValueError(f"The Arabic catalog is missing {command} {name}")
            if value[2] == escape(english):
                body = body[:value.start(2)] + escape(arabic) + body[value.end(2):]
            elif not re.search(r"[\u0621-\u064a]", value[2]):
                raise ValueError(f"The Arabic catalog contains an unexpected value for {command} {name}")
        commands = commands[:node.start(2)] + body + commands[node.end(2):]
    return catalog[:match.start(2)] + commands + catalog[match.end(2):]


def localize(path):
    catalog = path.read_bytes().decode("utf-8")
    localized = localize_component(catalog, "GenericCommands", COMMANDS)
    localized = localize_component(localized, "DrawImpressCommands", DRAW_IMPRESS)
    if localized != catalog:
        path.write_bytes(localized.encode("utf-8"))


if __name__ == "__main__":
    localize(Path(sys.argv[1]))
