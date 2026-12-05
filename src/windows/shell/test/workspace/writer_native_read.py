"""Read the full text of the synthetic Writer document in its existing native frame."""
import base64
import sys

import uno


def read_writer(pipe, tab):
    local = uno.getComponentContext()
    resolver = local.ServiceManager.createInstanceWithContext("com.sun.star.bridge.UnoUrlResolver", local)
    context = resolver.resolve("uno:pipe,name=" + pipe + ";urp;StarOffice.ComponentContext")
    desktop = context.ServiceManager.createInstanceWithContext("com.sun.star.frame.Desktop", context)
    frame, = (frame for frame in desktop.Frames if frame.Name == "MoDocsTab" + str(int(tab)))
    model = frame.Controller.Model
    if not model.supportsService("com.sun.star.text.TextDocument"):
        raise ValueError("Expected a Writer document")
    return model.Text.String


if __name__ == "__main__":
    pipe, tab, _stage = sys.argv[1:]
    print(base64.b64encode(read_writer(pipe, tab).encode("utf-8")).decode("ascii"))
