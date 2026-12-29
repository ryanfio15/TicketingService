"""Lists your slices, their servers and when each lease ends. Changes nothing."""
from common import manager, show

for slice_ in manager().get_slices():
    show(slice_)
