# Same-class variant swap in place (#637)

`source.neo`, `variant-swap.json`, and `Generated/` mirror the Neowyn machine
that lost its GameObject on `ToVariant`: a placed object whose constructor
builds a ctor-argument `Art` child, root variants that override `Collider` and
`SortingGroup`, and a `Ready` variant whose child override swaps the sprite.

The fixture was exported at compiler revision 20 from the neo-compose producer
at `8ba64c7886b3630cdf7834aba98c5764b3e01cee`, through a temporary source-parity
case (`writeSourceParityExport`, namespace `NeoCompose.Tests.VariantSwapInPlace`).
The case added what the world-object schema fixture lacks: a default sorting
layer with an `Assets.SortingLayers` member, an `Images` registry declaring
`MachineArt` as `Files/Images/machine art.png`, and every export partition
merged into the export's values. `Probe.ProbeCheck` is that case's parity probe
and returns 1. Producer staged-diff SHA256:
`48c3d8ac7b708978f77fd16159c04ba2a27248949c249d02e45af501eedab2ae`.
Export SHA256:
`e155bbec01f6ab81d78a0dcb8eb0810d62fb99fde9a59b2aac2e5962015f83b0`.
No compiled-body or revision stamps were edited.
