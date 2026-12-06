import 'package:flutter/material.dart';

class DonutPicture extends StatelessWidget {
  final String picture;
  final BoxFit fit;

  const DonutPicture({
    super.key,
    required this.picture,
    this.fit = BoxFit.contain,
  });

  @override
  Widget build(BuildContext context) {
    if (picture.isEmpty) return const _ImagePlaceholder();

    final uri = Uri.tryParse(picture);
    final isNetworkImage =
        uri != null && (uri.scheme == 'http' || uri.scheme == 'https');
    final assetPath = picture.startsWith('assets/')
        ? picture
        : 'assets/$picture';

    if (isNetworkImage) {
      return Image.network(
        picture,
        fit: fit,
        errorBuilder: (_, _, _) => const _ImagePlaceholder(),
      );
    }

    return Image.asset(
      assetPath,
      fit: fit,
      errorBuilder: (_, _, _) => const _ImagePlaceholder(),
    );
  }
}

class _ImagePlaceholder extends StatelessWidget {
  const _ImagePlaceholder();

  @override
  Widget build(BuildContext context) {
    return const ColoredBox(
      color: Color(0xFFF7F7F7),
      child: Center(child: Icon(Icons.cake_outlined, size: 48)),
    );
  }
}
