"""Display projection for the pinned pyte decoder used by CLI acceptance.

Overwriting/erasing the first half of a wide glyph can leave an empty stub in
pyte 0.8.2. Its display property indexes that stub's empty string. Treat an
orphan stub as a blank cell, preserving the decoded buffer and all attributes.
"""
from wcwidth import wcwidth


class CellDisplay:
    @property
    def display(self):
        rows = []
        for y in range(self.lines):
            text = []
            skip_stub = False
            for x in range(self.columns):
                if skip_stub:
                    skip_stub = False
                    continue
                value = self.buffer[y][x].data or ' '
                assert sum(map(wcwidth, value[1:])) == 0
                skip_stub = wcwidth(value[0]) == 2
                text.append(value)
            rows.append(''.join(text))
        return rows
