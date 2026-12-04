import 'package:donut_repository/src/entities/donut_entity.dart';

import 'models.dart';

class Donut {
  String donutId;
  String picture;
  bool isFilled;
  bool isGlazed;
  String name;
  String description;
  double price;
  double discount;
  int availableQuantity;
  Macros macros;

  Donut({
    required this.donutId,
    required this.picture,
    required this.isFilled,
    required this.isGlazed,
    required this.name,
    required this.description,
    required this.price,
    required this.discount,
    this.availableQuantity = 100,
    required this.macros,
  });

  DonutEntity toEntity() {
    return DonutEntity(
      donutId: donutId,
      picture: picture,
      isFilled: isFilled,
      isGlazed: isGlazed,
      name: name,
      description: description,
      price: price,
      discount: discount,
      availableQuantity: availableQuantity,
      macros: macros,
    );
  }

  static Donut fromEntity(DonutEntity entity) {
    return Donut(
      donutId: entity.donutId,
      picture: entity.picture,
      isFilled: entity.isFilled,
      isGlazed: entity.isGlazed,
      name: entity.name,
      description: entity.description,
      price: entity.price,
      discount: entity.discount,
      availableQuantity: entity.availableQuantity,
      macros: entity.macros,
    );
  }
}
