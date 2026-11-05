"""Regression checks for the acceptance decoder, independent of Automaton."""
import argparse
import hashlib
import pathlib
import sys
import unittest

parser = argparse.ArgumentParser()
parser.add_argument('--wheels', required=True)
args = parser.parse_args()
for filename, digest in [
    ('pyte-0.8.2-py3-none-any.whl', '85db42a35798a5aafa96ac4d8da78b090b2c933248819157fc0e6f78876a0135'),
    ('wcwidth-0.2.13-py2.py3-none-any.whl', '3da69048e4540d84af32131829ff948f1e022c1c6bdb8d6102117aac784f6859'),
]:
    wheel = pathlib.Path(args.wheels).resolve() / filename
    assert hashlib.sha256(wheel.read_bytes()).hexdigest() == digest
    sys.path.insert(0, str(wheel))
import pyte
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / 'fixtures'))
from vt_screen import CellDisplay


class Screen(CellDisplay, pyte.Screen):
    pass


class DisplayTests(unittest.TestCase):
    def test_normal_unicode_and_combining_text_matches_upstream(self):
        for text in ['plain text', '\u03b1 \U0001f600 cafe\u0301', '\u754c\u754c\r\nnext']:
            original, corrected = pyte.Screen(20, 3), Screen(20, 3)
            for screen in [original, corrected]:
                pyte.Stream(screen).feed(text)
            self.assertEqual(original.display, corrected.display)

    def test_overwritten_wide_glyph_reproduces_upstream_crash(self):
        screen = pyte.Screen(8, 2)
        pyte.Stream(screen).feed('\U0001f600\rX')
        with self.assertRaises(IndexError):
            _ = screen.display

    def test_orphan_stub_is_blank_and_does_not_mutate_cells(self):
        screen = Screen(8, 2)
        pyte.Stream(screen).feed('\U0001f600\r\x1b[31mX')
        before = [screen.buffer[0][x] for x in range(8)]
        self.assertEqual('X       ', screen.display[0])
        self.assertEqual(before, [screen.buffer[0][x] for x in range(8)])
        self.assertEqual('', screen.buffer[0][1].data)
        self.assertEqual('red', screen.buffer[0][0].fg)

    def test_wide_glyph_stub_is_not_rendered_twice(self):
        screen = Screen(8, 2)
        pyte.Stream(screen).feed('\U0001f600X')
        self.assertEqual('\U0001f600X     ', screen.display[0])


unittest.main(argv=[sys.argv[0]])
